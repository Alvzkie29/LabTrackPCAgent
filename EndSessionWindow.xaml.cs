using System.Windows;
using System.Windows.Media;

namespace LabTrackAgent;

using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using Forms = System.Windows.Forms;

/// <summary>A collapsible session bar. "End Session" locks the PC again.</summary>
public partial class EndSessionWindow : Window
{
    private bool _allowClose;
    private bool _positionInitialized;
    private bool _isDragging;
    private bool _updatingPresentation;
    private bool _isCompact;
    private enum DockSide { None, Left, Right }
    private DockSide _dockSide;
    private const double DockThreshold = 32;
    private const double EdgeMargin = 4;
    private readonly Forms.NotifyIcon _trayIcon;
    private readonly Forms.ContextMenuStrip _trayMenu;
    private readonly System.Drawing.Icon _trayImage;
    private readonly System.Diagnostics.Stopwatch _elapsed = System.Diagnostics.Stopwatch.StartNew();
    private readonly System.Windows.Threading.DispatcherTimer _displayTimer;
    private DateTimeOffset? _sessionEndsAt;

    public event EventHandler? EndRequested;

    public EndSessionWindow(string fullName, string info)
    {
        InitializeComponent();

        NameText.Text = fullName;
        InfoText.Text = info;
        _displayTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _displayTimer.Tick += (_, _) => UpdateTimer();
        UpdateTimer();
        _displayTimer.Start();

        using (var resource = Application.GetResourceStream(new Uri("pack://application:,,,/LabTrackAgent;component/Assets/labtrack.ico")).Stream)
            _trayImage = new System.Drawing.Icon(resource, Forms.SystemInformation.SmallIconSize);

        _trayMenu = new Forms.ContextMenuStrip();
        _trayMenu.Items.Add("Show session", null, (_, _) => Dispatcher.Invoke(ShowFromTray));
        _trayMenu.Items.Add(new Forms.ToolStripSeparator());
        _trayMenu.Items.Add("End Session...", null, (_, _) => Dispatcher.Invoke(() =>
        {
            ShowFromTray();
            EndButton_Click(this, new RoutedEventArgs());
        }));
        _trayIcon = new Forms.NotifyIcon
        {
            Icon = _trayImage,
            Text = "LabTrack - session active",
            ContextMenuStrip = _trayMenu,
            Visible = true
        };
        _trayIcon.MouseClick += (_, e) =>
        {
            if (e.Button == Forms.MouseButtons.Left)
                Dispatcher.Invoke(ShowFromTray);
        };

        Loaded += (_, _) =>
        {
            if (_positionInitialized) return;
            var workArea = GetWorkArea();
            Left = workArea.Left + Math.Max(0, (workArea.Width - ActualWidth) / 2);
            Top = workArea.Top + 8;
            _positionInitialized = true;
        };
        SizeChanged += (_, _) => ClampPosition();

        // Close/X and Alt+F4 hide the bar; only confirmed End Session or Windows shutdown closes it.
        Application.Current.SessionEnding += OnSessionEnding;
        Closed += (_, _) =>
        {
            _displayTimer.Stop();
            _elapsed.Stop();
            Application.Current.SessionEnding -= OnSessionEnding;
            _trayIcon.Visible = false;
            _trayIcon.Dispose();
            _trayMenu.Dispose();
            _trayImage.Dispose();
        };
        Closing += (_, e) =>
        {
            if (_allowClose) return;
            e.Cancel = true;
            Hide();
        };
    }

    private void OnSessionEnding(object sender, SessionEndingCancelEventArgs e) => _allowClose = true;

    public void SetSessionEnd(DateTimeOffset endsAt)
    {
        _sessionEndsAt = endsAt;
        UpdateTimer();
    }

    private void UpdateTimer()
    {
        var duration = _sessionEndsAt is { } end ? end - DateTimeOffset.UtcNow : _elapsed.Elapsed;
        var seconds = Math.Max(0, (long)(_sessionEndsAt.HasValue
            ? Math.Ceiling(duration.TotalSeconds) : Math.Floor(duration.TotalSeconds)));
        var time = $"{seconds / 3600:00}:{seconds / 60 % 60:00}:{seconds % 60:00}";
        TimerText.Text = $"{(_sessionEndsAt.HasValue ? "Remaining" : "Elapsed")}: {time}";
        CompactTimerText.Text = time;
        CompactTimerText.ToolTip = TimerText.Text;
        DockedTimerText.Text = time;
        DockedTimerText.ToolTip = TimerText.Text;
    }

    private Rect GetWorkArea()
    {
        var handle = new WindowInteropHelper(this).Handle;
        if (handle == IntPtr.Zero) return SystemParameters.WorkArea;
        var area = Forms.Screen.FromHandle(handle).WorkingArea;
        var transform = PresentationSource.FromVisual(this)?.CompositionTarget?.TransformFromDevice ?? Matrix.Identity;
        return new Rect(transform.Transform(new Point(area.Left, area.Top)),
                        transform.Transform(new Point(area.Right, area.Bottom)));
    }

    private void ClampPosition()
    {
        if (!_positionInitialized || _isDragging || _updatingPresentation) return;
        var workArea = GetWorkArea();
        var preferredLeft = _dockSide switch
        {
            DockSide.Left => workArea.Left + EdgeMargin,
            DockSide.Right => workArea.Right - ActualWidth - EdgeMargin,
            _ => Left
        };
        Left = Math.Clamp(preferredLeft, workArea.Left, Math.Max(workArea.Left, workArea.Right - ActualWidth));
        Top = Math.Clamp(Top, workArea.Top, Math.Max(workArea.Top, workArea.Bottom - ActualHeight));
    }

    private void SessionBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        // Buttons keep their normal click actions. The logo and text are drag handles.
        for (var source = e.OriginalSource as DependencyObject; source is not null;)
        {
            if (source is ButtonBase) return;
            source = source is FrameworkContentElement content ? content.Parent : VisualTreeHelper.GetParent(source);
        }
        if (Mouse.LeftButton != MouseButtonState.Pressed) return;
        _isDragging = true;
        try { DragMove(); }
        finally { _isDragging = false; }
        DockToNearestEdge();
        e.Handled = true;
    }

    private void DockToNearestEdge()
    {
        var workArea = GetWorkArea();
        var nearLeft = Left <= workArea.Left + DockThreshold;
        var nearRight = Left + ActualWidth >= workArea.Right - DockThreshold;
        _dockSide = nearLeft && (!nearRight || Math.Abs(Left - workArea.Left) <= Math.Abs(workArea.Right - Left - ActualWidth))
            ? DockSide.Left
            : nearRight ? DockSide.Right : DockSide.None;
        UpdatePresentation();
    }

    private void UpdatePresentation()
    {
        _updatingPresentation = true;
        try
        {
            var docked = _dockSide != DockSide.None;
            ExpandedPanel.Visibility = !docked && !_isCompact ? Visibility.Visible : Visibility.Collapsed;
            CompactPanel.Visibility = !docked && _isCompact ? Visibility.Visible : Visibility.Collapsed;
            VerticalPanel.Visibility = docked ? Visibility.Visible : Visibility.Collapsed;
            Width = docked ? 70 : _isCompact ? 180 : 430;
            UpdateLayout();
        }
        finally { _updatingPresentation = false; }
        ClampPosition();
    }

    private void HideToTrayButton_Click(object sender, RoutedEventArgs e) => Hide();

    private void ShowFromTray()
    {
        Show();
        WindowState = WindowState.Normal;
        ClampPosition();
        Activate();
    }

    private void HideSessionButton_Click(object sender, RoutedEventArgs e)
    {
        _isCompact = true;
        UpdatePresentation();
        ShowSessionButton.Focus();
    }

    private void ShowSessionButton_Click(object sender, RoutedEventArgs e)
    {
        _isCompact = false;
        UpdatePresentation();
        HideSessionButton.Focus();
    }

    public void CloseForReal()
    {
        _allowClose = true;
        Close();
    }

    /// <summary>
    /// Called a few minutes before the class ends: brings the bar back from the tray, the
    /// collapsed tab or the side dock, and keeps it open so the student sees the warning.
    /// </summary>
    public void ShowClassEnding(int minutes)
    {
        _dockSide = DockSide.None;
        _isCompact = false;
        ShowFromTray();
        UpdatePresentation();
        HideSessionButton.IsEnabled = false; // the warning stays on screen

        InfoText.Text = minutes <= 1
            ? "Class ends in 1 minute. Save your work now."
            : $"Class ends in {minutes} minutes. Save your work.";
        InfoText.Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0xB4, 0x23, 0x18));
        InfoText.FontWeight = FontWeights.SemiBold;
        _trayIcon.Text = "LabTrack - class ending soon";

        System.Media.SystemSounds.Exclamation.Play();
        Activate();
    }

    private void EndButton_Click(object sender, RoutedEventArgs e)
    {
        var answer = MessageBox.Show(this, "End your session and lock this computer?",
            "LabTrack", MessageBoxButton.YesNo, MessageBoxImage.Question);

        if (answer == MessageBoxResult.Yes)
            EndRequested?.Invoke(this, EventArgs.Empty);
    }
}
