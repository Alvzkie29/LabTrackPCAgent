using System.Windows;
using LabTrackAgent.Models;
using LabTrackAgent.Services;

namespace LabTrackAgent;

public partial class MainWindow : Window
{
    private readonly AgentConfig _config;
    private readonly ApiClient _api;
    private readonly bool _lockActive;
    private KioskLock? _kiosk;
    private EndSessionWindow? _endSession;
    private AttendanceOptions? _options;
    private string _fullName = string.Empty;
    private string _loginPassword = string.Empty; // kept only while a password change is pending
    private bool _screenLocked; // true while the lock screen is showing
    private bool _allowClose;   // true only when Windows is shutting down or restarting
    private bool _syncingLoginPassword;

    // Master PC fallback: set when the server was unreachable and the Master PC checked the login.
    private bool _offline;
    private string _offlineId = string.Empty;
    private string _offlinePassword = string.Empty; // kept only until the attendance is queued

    // Class end: warn a few minutes before, then lock the PC for the next class.
    private const int LabUtcOffsetHours = 8;   // Philippine time, same as the server
    private const int WarningMinutes = 5;
    private TimeOnly? _classEnd;               // end time of the class the student recorded
    private DateTimeOffset? _classDeadline;
    private System.Windows.Threading.DispatcherTimer? _classTimer;
    private bool _classWarned;


    // Hide the poster panel when the window is too narrow for a split layout.
    private void Root_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        bool wide = e.NewSize.Width >= 960;
        ArtPanel.Visibility = wide ? Visibility.Visible : Visibility.Collapsed;
        ArtColumn.Width = wide ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
    }

    public MainWindow()
    {
        InitializeComponent();

        _config = AgentConfig.Load();
        _api = new ApiClient(_config);
        _api.Searching += ShowSearching;
        Loaded += async (_, _) =>
        {
            _connectionTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(30) };
            _connectionTimer.Tick += async (_, _) => await CheckConnectionAsync();
            _connectionTimer.Start();
            await CheckConnectionAsync();
        };

        _lockActive = _config.LockEnabled;
        if (_lockActive)
            EnterLockMode();
        else
            KioskLock.ClearPolicies(); // safety net: undoes a lock left on by a crash
    }

    // ---------- Lock mode ----------

    private void EnterLockMode()
    {
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        WindowState = WindowState.Maximized;
        Topmost = true;
        ShowInTaskbar = false;

        _kiosk = new KioskLock();
        _screenLocked = true;
        _kiosk.Enable();

        // Alt+F4 and the close button do nothing, except when Windows itself is shutting down or restarting.
        Application.Current.SessionEnding += (_, _) => _allowClose = true;
        Closing += (_, e) => { if (!_allowClose) e.Cancel = true; };

        // If something steals focus while the screen is locked, take it back.
        Deactivated += (_, _) =>
        {
            if (_screenLocked)
                Dispatcher.InvokeAsync(() => { Activate(); Focus(); });
        };

        Closed += (_, _) => _kiosk?.Disable();
    }

    private void Unlock(bool alreadyRecorded)
    {
        if (!_lockActive)
        {
            // Development mode (lock off): show a message and close.
            MessageBox.Show(this,
                alreadyRecorded
                    ? "Your attendance for this class was already recorded. Welcome back!"
                    : "Your attendance has been recorded. Welcome!",
                "LabTrack", MessageBoxButton.OK, MessageBoxImage.Information);
            Close();
            return;
        }

        // Lock mode: release the PC and show the small "End Session" bar.
        _screenLocked = false;
        _kiosk?.Disable();
        Hide();

        _endSession = new EndSessionWindow(_fullName,
        _offline ? "Attendance saved on the Master PC"
        : alreadyRecorded ? "Attendance already recorded" : "Attendance recorded");
        _endSession.EndRequested += (_, _) => EndSession();
        _endSession.Show();
        StartClassTimer();
    }

    private void UnlockForStaff()
    {
        if (!_lockActive)
        {
            MessageBox.Show(this, "Unlocked for maintenance. No attendance was recorded.",
                "LabTrack", MessageBoxButton.OK, MessageBoxImage.Information);
            Close();
            return;
        }

        _screenLocked = false;
        _kiosk?.Disable();
        Hide();

        // Same End Session bar as a student; pressing it locks the PC again.
        _endSession = new EndSessionWindow(_fullName, "Maintenance · no attendance recorded");
        _endSession.EndRequested += (_, _) => EndSession();
        _endSession.Show();
    }

    private void EndSession()
    {
        StopClassTimer();
        _endSession?.CloseForReal();
        _endSession = null;

        ResetToLogin();
        StudentIdBox.Clear();

        _screenLocked = true;
        Show();
        WindowState = WindowState.Maximized;
        Topmost = true;
        Activate();
        _kiosk?.Enable();
    }
    // ---------- Class end: warning, then lock ----------

    /// <summary>The end time of the class the student picked, from the options the server (or Master PC) sent.</summary>
    private TimeOnly? FindClassEnd(int sectionId)
    {
        if (_options is null) return null;

        var chosen = _options.Suggested?.SectionId == sectionId
            ? _options.Suggested
            : _options.Alternatives.FirstOrDefault(a => a.SectionId == sectionId);
        if (chosen is null) return null;

        // Works whether EndTime is a TimeOnly or text like "10:00:00".
        return TimeOnly.TryParse(Convert.ToString(chosen.EndTime, System.Globalization.CultureInfo.InvariantCulture),
            System.Globalization.CultureInfo.InvariantCulture, out var end) ? end : null;
    }

    private void StartClassTimer()
    {
        var classEnd = _classEnd;
        StopClassTimer();
        _classEnd = classEnd;
        if (_classEnd is null) return;

        // If the class has already ended (a late login), give the same short warning period
        // instead of locking the instant the student gets in.
        var now = TimeOnly.FromDateTime(DateTime.UtcNow.AddHours(LabUtcOffsetHours));
        if (now >= _classEnd.Value)
            _classEnd = now.AddMinutes(WarningMinutes);

        var remaining = _classEnd.Value.ToTimeSpan() - now.ToTimeSpan();
        if (remaining < TimeSpan.Zero) remaining += TimeSpan.FromDays(1);
        _classDeadline = DateTimeOffset.UtcNow + remaining;
        _endSession?.SetSessionEnd(_classDeadline.Value);

        _classWarned = false;
        _classTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(10) };
        _classTimer.Tick += (_, _) => CheckClassEnd();
        _classTimer.Start();
        CheckClassEnd();
    }

    private void StopClassTimer()
    {
        _classTimer?.Stop();
        _classTimer = null;
        _classEnd = null;
        _classDeadline = null;
    }

    private void CheckClassEnd()
    {
        if (_classDeadline is null) return;

        var minutesLeft = (_classDeadline.Value - DateTimeOffset.UtcNow).TotalMinutes;

        if (minutesLeft <= 0)
        {
            // Time is up: lock the PC for the next class, the same as pressing End Session.
            EndSession();
            StatusText.Foreground = System.Windows.Media.Brushes.LightGray;
            StatusText.Text = "The class has ended, so this computer was locked for the next class.";
            return;
        }

        if (minutesLeft <= WarningMinutes && !_classWarned)
        {
            _classWarned = true;
            _endSession?.ShowClassEnding((int)Math.Ceiling(minutesLeft));
        }
    }


    // ---------- Screen 1: login ----------

    private void LoginPassword_Changed(object sender, RoutedEventArgs e)
    {
        PasswordBox.Tag = PasswordBox.SecurePassword.Length == 0 ? "Empty" : "Filled";
        if (_syncingLoginPassword || RevealedPasswordBox is null) return;

        _syncingLoginPassword = true;
        try
        {
            RevealedPasswordBox.Text = ShowPasswordToggle?.IsChecked == true ? PasswordBox.Password : string.Empty;
        }
        finally { _syncingLoginPassword = false; }
    }

    private void RevealedPassword_Changed(object sender, System.Windows.Controls.TextChangedEventArgs e)
    {
        if (_syncingLoginPassword || PasswordBox is null) return;
        _syncingLoginPassword = true;
        try { PasswordBox.Password = RevealedPasswordBox.Text; }
        finally { _syncingLoginPassword = false; }
    }

    private void PasswordVisibility_Changed(object sender, RoutedEventArgs e)
    {
        if (PasswordBox is null || RevealedPasswordBox is null) return;
        var reveal = ShowPasswordToggle.IsChecked == true;
        _syncingLoginPassword = true;
        try { RevealedPasswordBox.Text = reveal ? PasswordBox.Password : string.Empty; }
        finally { _syncingLoginPassword = false; }

        PasswordBox.Visibility = reveal ? Visibility.Collapsed : Visibility.Visible;
        RevealedPasswordBox.Visibility = reveal ? Visibility.Visible : Visibility.Collapsed;
        var action = reveal ? "Hide password" : "Show password";
        ShowPasswordToggle.ToolTip = action;
        System.Windows.Automation.AutomationProperties.SetName(ShowPasswordToggle, action);
        if (reveal)
        {
            RevealedPasswordBox.Focus();
            RevealedPasswordBox.CaretIndex = RevealedPasswordBox.Text.Length;
        }
        else { PasswordBox.Focus(); }
    }

    private async void LoginButton_Click(object sender, RoutedEventArgs e)
    {
        var studentId = StudentIdBox.Text.Trim();
        var password = PasswordBox.Password;

        if (string.IsNullOrWhiteSpace(studentId) || string.IsNullOrWhiteSpace(password))
        {
            ShowLoginError("Please enter both your Student ID and password.");
            return;
        }

        LoginButton.IsEnabled = false;
        ShowPasswordToggle.IsChecked = false;
        StatusText.Foreground = System.Windows.Media.Brushes.LightGray;
        StatusText.Text = "Signing in...";

        var login = await _api.LoginAsync(studentId, password);
        if (login.Unreachable)
            SetConnection(WarningBrush, "\u25CF Not connected to the LabTrack Server. This PC keeps looking for it every 30 seconds.");
        else
        {
            HideEmergencyOption();
            SetConnection(ConnectedBrush, _api.Server.Moved
                ? $"\u25CF Connected to the LabTrack Server at its new address, {_api.Server.Current.Host}."
                : "\u25CF Connected to the LabTrack Server.");
        }
        if (!login.Success)
        {
            if (login.Unreachable)
            {
                await TryMasterPcAsync(studentId, password, login.Error);
                return;
            }

            ShowLoginError(login.Error ?? "Login failed. Please check your credentials.");
            return;
        }

        var roles = login.Data!.Roles;

        // Staff unlock the PC for maintenance. No attendance is recorded.
        if (roles.Contains("LabAssistant") || roles.Contains("Custodian") || roles.Contains("Administrator"))
        {
            _fullName = login.Data.FullName;
            PasswordBox.Clear();
            StatusText.Text = "Unlocking for maintenance...";

            var unlock = await _api.StaffUnlockAsync(_config.PcIdentifier);
            if (!unlock.Success)
            {
                _api.ClearSession();
                ShowLoginError(unlock.Error ?? "Could not unlock this computer.");
                return;
            }

            UnlockForStaff();
            return;
        }

        if (!roles.Contains("Student"))
        {
            _api.ClearSession();
            ShowLoginError("Only student and laboratory staff accounts can log in on lab computers.");
            return;
        }

        _fullName = login.Data.FullName;
        PasswordBox.Clear(); // don't leave the password in the box

        // Accounts that still have the starting password must set a new one first.
        if (login.Data.MustChangePassword)
        {
            _loginPassword = password; // needed once, to prove who is changing it
            ShowChangePasswordPanel();
            return;
        }

        StatusText.Text = "Finding your class...";
        await LoadClassesAsync();
    }

    // ---------- Connection to the Server (sign-in screen) ----------

    private System.Windows.Threading.DispatcherTimer? _connectionTimer;
    private bool _checkingConnection;
    private int _failedChecks; // in a row; one slow moment on the network should not show "Not connected"

    private static readonly System.Windows.Media.Brush ConnectedBrush = Frozen("#027A48");
    private static readonly System.Windows.Media.Brush WorkingBrush = Frozen("#847A75");
    private static readonly System.Windows.Media.Brush WarningBrush = Frozen("#B54708");

    private static System.Windows.Media.Brush Frozen(string color)
    {
        var brush = (System.Windows.Media.SolidColorBrush)new System.Windows.Media.BrushConverter().ConvertFromString(color)!;
        brush.Freeze();
        return brush;
    }

    /// <summary>
    /// Checks the Server while the sign-in screen is showing. If its address stopped answering (for example
    /// after the network or hotspot changed), the agent looks for it on the network and switches to it.
    /// </summary>
    private async Task CheckConnectionAsync()
    {
        if (_checkingConnection || LoginPanel.Visibility != Visibility.Visible) return;
        _checkingConnection = true;
        try
        {
            switch (await _api.CheckServerAsync())
            {
                case ConnectionState.Connected:
                    _failedChecks = 0;
                    SetConnection(ConnectedBrush, "\u25CF Connected to the LabTrack Server.");
                    HideEmergencyOption();
                    break;
                case ConnectionState.FoundAtNewAddress:
                    _failedChecks = 0;
                    SetConnection(ConnectedBrush, $"\u25CF Connected. The LabTrack Server changed its network address and this PC found it at {_api.Server.Current.Host}.");
                    HideEmergencyOption();
                    break;
                default:
                    if (++_failedChecks < 2)
                    {
                        SetConnection(WorkingBrush, "\u25CF The connection to the LabTrack Server is slow. Checking again...");
                        _ = RecheckSoonAsync();
                        break;
                    }
                    SetConnection(WarningBrush, "\u25CF Not connected to the LabTrack Server. This PC keeps looking for it every 30 seconds. "
                        + "You can still try to sign in. If this message stays, please tell the laboratory assistant.");
                    break;
            }
        }
        finally
        {
            _checkingConnection = false;
        }
    }

    /// <summary>After a first failed check, look again in a few seconds instead of waiting for the next 30-second check.</summary>
    private async Task RecheckSoonAsync()
    {
        await Task.Delay(TimeSpan.FromSeconds(5));
        await CheckConnectionAsync();
    }

    private void SetConnection(System.Windows.Media.Brush brush, string text)
    {
        ConnectionText.Foreground = brush;
        ConnectionText.Text = text;
    }

    /// <summary>While a request looks for the Server at a new address, say so instead of looking frozen.</summary>
    private void ShowSearching(string message)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.InvokeAsync(() => ShowSearching(message));
            return;
        }
        SetConnection(WorkingBrush, "\u25CF " + message);
        if (LoginPanel.Visibility == Visibility.Visible && !LoginButton.IsEnabled)
        {
            StatusText.Foreground = System.Windows.Media.Brushes.Gray;
            StatusText.Text = message;
        }
        else if (ConfirmPanel.Visibility == Visibility.Visible)
        {
            ConfirmStatusText.Foreground = System.Windows.Media.Brushes.Gray;
            ConfirmStatusText.Text = message;
        }
    }

    private void ShowLoginError(string message)
    {
        LoginButton.IsEnabled = true;
        StatusText.Foreground = System.Windows.Media.Brushes.OrangeRed;
        StatusText.Text = message;
    }
    // ---------- Offline: Master PC fallback, then the emergency code ----------

    private async Task TryMasterPcAsync(string studentId, string password, string? serverError)
    {
        if (!_api.HasMasterPc)
        {
            ShowLoginError(serverError ?? "Can't connect to the LabTrack Server. Please tell the laboratory assistant.");
            ShowEmergencyOption();
            return;
        }

        StatusText.Text = "Server not reachable. Trying the Master PC...";

        var offline = await _api.OfflineOptionsAsync(studentId, password, _config.PcIdentifier);
        if (offline.Unreachable)
        {
            ShowLoginError(ConnectionMessages.Both(serverError, offline.Error));
            ShowEmergencyOption();
            return;
        }
        if (!offline.Success)
        {
            ShowLoginError(offline.Error ?? "Login failed. Please check your credentials.");
            return;
        }

        _offline = true;
        _offlineId = studentId;
        _offlinePassword = password;
        _fullName = offline.Data!.FullName;
        PasswordBox.Clear();

        _options = offline.Data;
        ShowConfirmPanel(_options, _fullName);
    }

    private void ShowEmergencyOption()
    {
        if (string.IsNullOrWhiteSpace(_config.EmergencyCodeHash)) return; // no code set for this PC
        EmergencyCodeBox.Clear();
        EmergencyPanel.Visibility = Visibility.Visible;
    }

    /// <summary>
    /// The Server answers again: the emergency unlock is no longer needed, so students sign in normally.
    /// The offline error under the sign-in button is cleared too, unless the student is typing a code.
    /// </summary>
    private void HideEmergencyOption()
    {
        if (EmergencyPanel.Visibility != Visibility.Visible || EmergencyCodeBox.IsKeyboardFocusWithin) return;
        EmergencyCodeBox.Clear();
        EmergencyPanel.Visibility = Visibility.Collapsed;
        if (LoginButton.IsEnabled)
        {
            StatusText.Foreground = ConnectedBrush;
            StatusText.Text = "The LabTrack Server is back. Please sign in again.";
        }
    }

    private async void EmergencyButton_Click(object sender, RoutedEventArgs e)
    {
        var typed = EmergencyCodeBox.Password;
        EmergencyCodeBox.Clear();

        if (!EmergencyCodeIsValid(typed))
        {
            // A short pause makes guessing slow.
            EmergencyButton.IsEnabled = false;
            ShowLoginError("That emergency code is not correct.");
            await Task.Delay(3000);
            EmergencyButton.IsEnabled = true;
            return;
        }

        EmergencyPanel.Visibility = Visibility.Collapsed;
        StatusText.Text = string.Empty;

        if (!_lockActive)
        {
            MessageBox.Show(this, "Emergency unlock. No attendance was recorded.",
                "LabTrack", MessageBoxButton.OK, MessageBoxImage.Information);
            Close();
            return;
        }

        _screenLocked = false;
        _kiosk?.Disable();
        Hide();

        _endSession = new EndSessionWindow("Emergency unlock", "Offline · no attendance recorded");
        _endSession.EndRequested += (_, _) => EndSession();
        _endSession.Show();
    }

    /// <summary>Checks a typed code against the stored "salt:hash" (PBKDF2-SHA256, 100,000 rounds).</summary>
    private bool EmergencyCodeIsValid(string typed)
    {
        try
        {
            var parts = (_config.EmergencyCodeHash ?? string.Empty).Split(':');
            if (parts.Length != 2 || string.IsNullOrEmpty(typed)) return false;

            var salt = Convert.FromBase64String(parts[0]);
            var expected = Convert.FromBase64String(parts[1]);
            var actual = System.Security.Cryptography.Rfc2898DeriveBytes.Pbkdf2(
                typed, salt, 100000, System.Security.Cryptography.HashAlgorithmName.SHA256, expected.Length);

            return System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(actual, expected);
        }
        catch (FormatException)
        {
            return false; // the stored value is not a valid hash
        }
    }

    // ---------- Screen 3: set a new password ----------

    private void ShowChangePasswordPanel()
    {
        ChangeWelcomeText.Text = $"Welcome, {_fullName}";
        NewPasswordBox.Clear();
        ConfirmPasswordBox.Clear();
        ChangeStatusText.Text = string.Empty;
        SaveNewPasswordButton.IsEnabled = true;
        CancelChangeButton.IsEnabled = true;

        LoginPanel.Visibility = Visibility.Collapsed;
        NewPasswordPanel.Visibility = Visibility.Visible;
    }

    private async void SaveNewPasswordButton_Click(object sender, RoutedEventArgs e)
    {
        var newPassword = NewPasswordBox.Password;

        if (newPassword.Length < 6)
        {
            ShowChangeError("Use at least 6 characters.");
            return;
        }
        if (newPassword != ConfirmPasswordBox.Password)
        {
            ShowChangeError("The two passwords don't match.");
            return;
        }
        if (newPassword == _loginPassword)
        {
            ShowChangeError("Choose a password different from your starting password.");
            return;
        }

        SaveNewPasswordButton.IsEnabled = false;
        CancelChangeButton.IsEnabled = false;
        ChangeStatusText.Foreground = System.Windows.Media.Brushes.LightGray;
        ChangeStatusText.Text = "Saving your new password...";

        var result = await _api.ChangePasswordAsync(_loginPassword, newPassword);
        if (!result.Success)
        {
            ShowChangeError(result.Error ?? "Could not change the password.");
            return;
        }

        _loginPassword = string.Empty;
        NewPasswordBox.Clear();
        ConfirmPasswordBox.Clear();

        ChangeStatusText.Text = "Finding your class...";
        await LoadClassesAsync();
    }

    private void ShowChangeError(string message)
    {
        SaveNewPasswordButton.IsEnabled = true;
        CancelChangeButton.IsEnabled = true;
        ChangeStatusText.Foreground = System.Windows.Media.Brushes.OrangeRed;
        ChangeStatusText.Text = message;
    }

    private void CancelChangeButton_Click(object sender, RoutedEventArgs e) => ResetToLogin();

    // ---------- Screen 2: confirm the class ----------

    private async Task LoadClassesAsync()
    {
        var options = await _api.GetOptionsAsync(_config.PcIdentifier);
        if (!options.Success)
        {
            ResetToLogin();
            ShowLoginError(options.Error ?? "Could not load your class.");
            return;
        }

        _options = options.Data!;
        ShowConfirmPanel(_options, _fullName);
    }

    private void ShowConfirmPanel(AttendanceOptions options, string fullName)
    {
        WelcomeText.Text = $"Welcome, {fullName}";
        ConfirmStatusText.Text = string.Empty;

        // The dropdown always lists all of the student's classes in this lab today, with the
        // recommended one first and already selected, so the student can still pick another.
        var classes = new List<SectionOption>();
        if (options.Suggested is not null)
        {
            options.Suggested.IsRecommended = true;
            classes.Add(options.Suggested);
        }
        classes.AddRange(options.Alternatives);

        OtherClassesBox.ItemsSource = classes;
        OtherClassesBox.DisplayMemberPath = nameof(SectionOption.Display);
        OtherClassesBox.SelectedIndex = options.Suggested is not null ? 0 : -1;

        var hasSuggestion = options.Suggested is not null;

        if (hasSuggestion)
        {
            PromptText.Text = "This session matches your assigned schedule. You can choose a different class from the list below.";
            SuggestedLabel.Text = "RECOMMENDED SESSION";
            SuggestedText.Text = options.Suggested!.Display;
            SuggestedEligibilityText.Text = options.Suggested.EligibilityMessage;
            SuggestedEligibilityText.Foreground = options.Suggested.CanConfirm
                ? System.Windows.Media.Brushes.DarkGreen : System.Windows.Media.Brushes.DarkGoldenrod;
        }
        else
        {
            PromptText.Text = "No assigned session is available right now.";
            SuggestedLabel.Text = "SESSION AVAILABILITY";
            SuggestedText.Text = options.ScheduleMessage;
            SuggestedEligibilityText.Text = "Ask laboratory staff to check your class list and schedule if this looks incorrect.";
            SuggestedEligibilityText.Foreground = System.Windows.Media.Brushes.DarkGoldenrod;
        }

        // One button records whatever is selected in the dropdown.
        YesButton.Visibility = Visibility.Collapsed;
        ChooseOtherButton.Visibility = Visibility.Collapsed;
        SetListVisible(classes.Count > 0);
        OtherClassesBox_SelectionChanged(OtherClassesBox, null!);

        SetConfirmControlsEnabled(true);
        LoginPanel.Visibility = Visibility.Collapsed;
        NewPasswordPanel.Visibility = Visibility.Collapsed;
        ConfirmPanel.Visibility = Visibility.Visible;
    }

    private void SetListVisible(bool visible)
    {
        var state = visible ? Visibility.Visible : Visibility.Collapsed;
        ClassListLabel.Visibility = state;
        OtherClassesBox.Visibility = state;
        RecordSelectedButton.Visibility = state;
        SelectionEligibilityText.Visibility = state;
        SelectionEligibilityText.Text = "Unavailable sessions are marked in the list. Only your assigned session can be recorded.";
    }

    private void SetConfirmControlsEnabled(bool enabled)
    {
        YesButton.IsEnabled = enabled && _options?.Suggested?.CanConfirm == true;
        ChooseOtherButton.IsEnabled = enabled;
        OtherClassesBox.IsEnabled = enabled;
        RecordSelectedButton.IsEnabled = enabled && OtherClassesBox.SelectedItem is SectionOption { CanConfirm: true };
        CancelButton.IsEnabled = enabled;
        RefreshScheduleButton.IsEnabled = enabled;
    }

    private async void YesButton_Click(object sender, RoutedEventArgs e)
    {
        if (_options?.Suggested is null) return;
        await RecordAsync(_options.Suggested);
    }

    private void ChooseOtherButton_Click(object sender, RoutedEventArgs e)
    {
        ChooseOtherButton.Visibility = Visibility.Collapsed;
        SetListVisible(true);
    }

    private async void RefreshScheduleButton_Click(object sender, RoutedEventArgs e)
    {
        SetConfirmControlsEnabled(false);
        await LoadClassesAsync();
    }

    private async void RecordSelectedButton_Click(object sender, RoutedEventArgs e)
    {
        if (OtherClassesBox.SelectedItem is not SectionOption selected)
        {
            ConfirmStatusText.Foreground = System.Windows.Media.Brushes.OrangeRed;
            ConfirmStatusText.Text = "Please choose your class from the list.";
            return;
        }

        await RecordAsync(selected);
    }

    private void OtherClassesBox_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (SelectionEligibilityText is null || RecordSelectedButton is null) return;
        var selected = OtherClassesBox.SelectedItem as SectionOption;
        RecordSelectedButton.IsEnabled = OtherClassesBox.IsEnabled && selected?.CanConfirm == true;
        SelectionEligibilityText.Text = selected?.EligibilityLabel
            ?? "Unavailable sessions are marked in the list. Only your assigned session can be recorded.";
    }

    private async Task RecordAsync(SectionOption option)
    {
        if (!option.CanConfirm)
        {
            ConfirmStatusText.Foreground = System.Windows.Media.Brushes.OrangeRed;
            ConfirmStatusText.Text = option.EligibilityMessage;
            return;
        }
        SetConfirmControlsEnabled(false);
        ConfirmStatusText.Foreground = System.Windows.Media.Brushes.DimGray;
        ConfirmStatusText.Text = "Recording your attendance...";

        var sectionId = option.SectionId;
        var result = _offline
            ? await _api.OfflineConfirmAsync(_offlineId, _offlinePassword, _config.PcIdentifier, sectionId)
            : await _api.ConfirmAsync(_config.PcIdentifier, sectionId);

        if (result.Success)
        {
            _classEnd = FindClassEnd(sectionId);
            Unlock(result.Data!.AlreadyRecorded);
            return;
        }


        ConfirmStatusText.Foreground = System.Windows.Media.Brushes.OrangeRed;
        ConfirmStatusText.Text = result.Error ?? "Could not record your attendance.";
        SetConfirmControlsEnabled(true);
    }

    private void CancelButton_Click(object sender, RoutedEventArgs e) => ResetToLogin();

    private void ResetToLogin()
    {
        _api.ClearSession();
        _options = null;
        _loginPassword = string.Empty;
        _offline = false;
        _offlineId = string.Empty;
        _offlinePassword = string.Empty;
        EmergencyPanel.Visibility = Visibility.Collapsed;

        PasswordBox.Clear();
        NewPasswordBox.Clear();
        ConfirmPasswordBox.Clear();
        ShowPasswordToggle.IsChecked = false;
        StatusText.Text = string.Empty;
        LoginButton.IsEnabled = true;

        ConfirmPanel.Visibility = Visibility.Collapsed;
        NewPasswordPanel.Visibility = Visibility.Collapsed;
        LoginPanel.Visibility = Visibility.Visible;
    }
}
