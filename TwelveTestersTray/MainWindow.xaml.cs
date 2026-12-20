using System.Windows;
using System.ComponentModel;
using System.Windows.Controls;
using TwelveTestersTray.Views;
using TwelveTestersTray.Services;
using Button = System.Windows.Controls.Button;
using UserControl = System.Windows.Controls.UserControl;

namespace TwelveTestersTray;

public partial class MainWindow : Window
{
    private TrayContext? controller;
    private readonly Dictionary<string, UserControl> pages = new();
    public bool AllowClose { get; set; }
    private bool placementReady;
    private bool wasMaximized;
    private readonly System.Windows.Threading.DispatcherTimer boundsTimer = new() { Interval = TimeSpan.FromMilliseconds(600) };

    private readonly System.Windows.Threading.DispatcherTimer statusTimer = new() { Interval = TimeSpan.FromSeconds(30) };
    public MainWindow()
    {
        InitializeComponent();
        FontFamily = (System.Windows.Media.FontFamily)FindResource("BodyFont");
        statusTimer.Tick += (_, _) => RefreshHeader();
        statusTimer.Start();
        SourceInitialized += (_, _) =>
        {
            WindowPlacement.Restore(this, controller?.Settings.WindowBounds);
            wasMaximized = WindowState == WindowState.Maximized;
        };
        Loaded += (_, _) => placementReady = true;
        LocationChanged += (_, _) => QueueSaveBounds();
        SizeChanged += (_, _) => QueueSaveBounds();
        StateChanged += (_, _) =>
        {
            if (WindowState != WindowState.Minimized) wasMaximized = WindowState == WindowState.Maximized;
            QueueSaveBounds();
        };
        boundsTimer.Tick += (_, _) => SaveBounds();
    }

    public void Attach(TrayContext context)
    {
        controller = context;
        pages["Today"] = new TodayView(context);
        pages["Testing"] = new TestingView(context);
        pages["Report"] = new ReportView(context);
        pages["Checkin"] = new CheckinView(context);
        pages["Account"] = new AccountView(context);
        pages["Settings"] = new SettingsView(context);
        context.StateChanged += Refresh;
        Navigate(context.Settings.LastPage);
    }

    private string currentPage = "Today";
    private bool syncingTabs;

    /// <summary>Keeps the highlighted tab matching the page actually shown (also undoes a tab click that was refused).</summary>
    private void SyncTabs()
    {
        syncingTabs = true;
        foreach (var tab in new[] { Tab_Today, Tab_Testing, Tab_Report, Tab_Checkin, Tab_Account, Tab_Settings })
            tab.IsChecked = (string)tab.Tag == currentPage;
        syncingTabs = false;
    }

    // Checked (not Click) so arrow-key selection in the tab strip navigates too.
    private void Tab_Checked(object sender, RoutedEventArgs e)
    {
        if (syncingTabs || controller == null) return;
        var page = (string)((FrameworkElement)sender).Tag;
        if (page != currentPage) Navigate(page);
        SyncTabs();
    }

    public void Navigate(string page, SessionInfo? session = null, bool autoStart = false)
    {
        if (controller == null) return;
        if (PageHost.Content is CheckinView currentCheckin && page != "Checkin" && !currentCheckin.TryLeave()) { SyncTabs(); return; }
        if (PageHost.Content is AccountView currentAccount && page != "Account") currentAccount.EndManualSignIn();
        if (!pages.TryGetValue(page, out var view)) { page = "Today"; view = pages[page]; }
        PageTitle.Text = page == "Checkin" ? "Check-in" : page;
        if (page != currentPage) NoticePanel.Visibility = Visibility.Collapsed; // a banner belongs to the page it was raised on
        currentPage = page;
        SyncTabs();
        PageHost.Content = view;
        controller.Settings.LastPage = page;
        controller.Settings.Save();
        if (session != null)
        {
            if (view is ReportView report) report.Select(session);
            if (view is CheckinView checkin) checkin.Select(session, autoStart);
        }
        Refresh();
    }

    /// <summary>True when the window is open, not minimised and has focus (so a balloon would be redundant).</summary>
    public bool IsInFront => IsVisible && IsActive && WindowState != WindowState.Minimized;

    /// <summary>Shows the post-run panel for a run that ended by itself, without stealing focus or yanking the
    /// user out of a check-in in progress (they get the banner and the panel is waiting on Testing).</summary>
    public void ShowRunEnded(SessionInfo session, string message)
    {
        if (PageHost.Content is not CheckinView) Navigate("Testing", session);
        ShowNotice(message);
    }

    public void ShowFromTray(string page = "Today", SessionInfo? session = null, bool autoStart = false)
    {
        Navigate(page, session, autoStart);
        Show();
        if (WindowState == WindowState.Minimized) WindowState = wasMaximized ? WindowState.Maximized : WindowState.Normal;
        Activate();
        Topmost = true;
        Topmost = false;
        Focus();
    }

    public void BeginManualSignIn()
    {
        ShowFromTray("Account");
        if (PageHost.Content is AccountView account) _ = account.BeginManualSignInAsync();
    }

    public void Refresh()
    {
        RefreshHeader();
        foreach (var view in pages.Values)
            if (view is IRefreshablePage refreshable) refreshable.Refresh();
    }

    private void RefreshHeader()
    {
        if (controller == null) return;
        var snap = controller.Snapshot;
        StatusLine.Text = controller.IsChecking ? "Checking…"
            : controller.Error != null ? controller.Error
            : snap == null ? "Waiting for first check"
            : $"{(snap.SignedIn ? "Signed in" : "Login needed")}  ·  {snap.Credits?.ToString() ?? "–"} credits  ·  {snap.DueToday} due  ·  {snap.CheckinsDue} check-ins  ·  Checked {snap.At:t}";
        if (snap != null && !controller.IsChecking && controller.Error == null)
            StatusLine.Text = $"{snap.Credits?.ToString() ?? "–"} credits · {snap.DueToday} due · {snap.CheckinsDue} check-ins · {snap.FeedbackIn} feedback · {snap.Requests.Count} requests · Checked {Math.Max(0, (int)(DateTime.Now - snap.At).TotalMinutes)} min ago";
        StatusLine.TextWrapping = TextWrapping.Wrap;
        LoginChip.Text = snap == null ? "Awaiting first check" : snap.SignedIn ? "Signed in" : "Login needed";
        LoginChip.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, snap?.SignedIn == true ? "SuccessBrush" : "WarningBrush");
        PhoneLine.Text = !controller.Settings.DeviceChecks ? "Phone checks off"
            : snap == null ? "Phone: awaiting first check"
            : snap?.Device is { Connected: true } phone ? "Phone: " + phone.Name + (string.IsNullOrEmpty(phone.AndroidVersion) ? "" : " · Android " + phone.AndroidVersion)
            : snap?.Device is { AdbFound: false } ? "ADB not found" : "No phone connected";
        DevicePicker.Visibility = controller.Settings.DeviceChecks ? Visibility.Visible : Visibility.Collapsed;
        if (!devicesLoaded && controller.Settings.DeviceChecks) _ = LoadDevicesAsync();
        RefreshStats(snap);
        RefreshButton.IsEnabled = !controller.IsChecking;
        RefreshLabel.Text = controller.IsChecking ? "Checking…" : "Check now";
        if (controller.IsChecking)
        {
            // Spin only the icon; the label must stay upright.
            if (RefreshIcon.RenderTransform is not System.Windows.Media.RotateTransform { IsFrozen: false })
            {
                var rotation = new System.Windows.Media.RotateTransform();
                RefreshIcon.RenderTransform = rotation;
                rotation.BeginAnimation(System.Windows.Media.RotateTransform.AngleProperty,
                    new System.Windows.Media.Animation.DoubleAnimation(0, 360, TimeSpan.FromSeconds(1)) { RepeatBehavior = System.Windows.Media.Animation.RepeatBehavior.Forever });
            }
        }
        else RefreshIcon.RenderTransform = System.Windows.Media.Transform.Identity;
    }

    private sealed record DeviceItem(string? Serial, string Label)
    {
        public override string ToString() => Label;
    }

    private bool devicesLoaded, loadingDevices;

    private void DevicePicker_DropDownOpened(object? sender, EventArgs e) => _ = LoadDevicesAsync();

    private async Task LoadDevicesAsync()
    {
        if (controller == null || loadingDevices) return;
        loadingDevices = true;
        try
        {
            var devices = await controller.Adb.ListDevicesAsync();
            var current = controller.Settings.DeviceSerial;
            var items = new List<DeviceItem> { new(null, "Auto (first connected)") };
            foreach (var d in devices)
            {
                var label = string.IsNullOrEmpty(d.Model) ? d.Serial : d.Model;
                if (!string.IsNullOrEmpty(d.AndroidVersion)) label += " · Android " + d.AndroidVersion;
                label += " · " + d.Serial;
                if (d.State != "device") label += $" ({d.State})";
                items.Add(new(d.Serial, label));
            }
            if (current != null && devices.All(d => d.Serial != current)) items.Add(new(current, current + " (not connected)"));
            syncingDevices = true;
            DevicePicker.ItemsSource = items;
            DevicePicker.SelectedItem = items.FirstOrDefault(i => i.Serial == current) ?? items[0];
            syncingDevices = false;
            devicesLoaded = true;
        }
        finally { loadingDevices = false; }
    }

    private bool syncingDevices;

    private void DevicePicker_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (syncingDevices || controller == null || DevicePicker.SelectedItem is not DeviceItem item) return;
        if (item.Serial == controller.Settings.DeviceSerial) return;
        controller.Settings.DeviceSerial = item.Serial;
        controller.Settings.Save();
        controller.Adb.PreferredSerial = item.Serial;
        _ = controller.CheckNowAsync();
    }

    /// <summary>Header stats bar: today's to-do progress plus the site counters.</summary>
    private void RefreshStats(Snapshot? snap)
    {
        // Progress counts only the daily check-ins (done today vs. done + still due), not the rest of the to-do list.
        var (done, total, _) = controller!.CheckinStats;
        ProgressBar.Value = total == 0 ? 0 : (double)done / total;
        ProgressText.Text = total == 0 ? (snap?.SignedIn == true ? "No check-ins due" : "No data yet")
            : done >= total ? $"All check-ins done · {done}/{total}" : $"{done} of {total} check-ins done";
        ProgressBar.SetResourceReference(System.Windows.Controls.Primitives.RangeBase.ForegroundProperty,
            total > 0 && done >= total ? "SuccessBrush" : "CyanBrush");
        StatsChips.Children.Clear();
        if (snap == null) return;
        void Chip(string label, string value, bool highlight = false, string? brush = null)
        {
            var text = new System.Windows.Controls.TextBlock { VerticalAlignment = VerticalAlignment.Center };
            text.Inlines.Add(new System.Windows.Documents.Run(value + " ") { FontWeight = FontWeights.SemiBold });
            text.Inlines.Add(new System.Windows.Documents.Run(label));
            text.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, brush ?? (highlight ? "WarningBrush" : "TextBrush"));
            var chip = new Border { Style = (Style)FindResource("Chip"), Margin = new Thickness(8, 0, 0, 0), Child = text };
            StatsChips.Children.Add(chip);
        }
        Chip("credits", snap.Credits?.ToString() ?? "–");
        Chip("due", snap.DueToday.ToString(), snap.DueToday > 0);
        var (ciDone, ciTotal, ciWeek) = controller.CheckinStats;
        Chip("check-ins today", $"{ciDone}/{ciTotal}", ciTotal > 0 && ciDone < ciTotal, ciTotal > 0 && ciDone >= ciTotal ? "SuccessBrush" : null);
        Chip("this week", ciWeek.ToString());
        Chip("feedback", snap.FeedbackIn.ToString());
        Chip("requests", snap.Requests.Count.ToString(), snap.Requests.Count > 0);
    }

    private Action? noticeAction;

    /// <summary>Inline banner. With <paramref name="actionText"/> it also shows a button that runs <paramref name="action"/>.</summary>
    public void ShowNotice(string message, bool confirmExit = false, string? actionText = null, Action? action = null)
    {
        noticeAction = action;
        NoticeActionButton.Content = actionText;
        NoticeActionButton.Visibility = actionText != null && action != null ? Visibility.Visible : Visibility.Collapsed;
        if (actionText != null) PageUi.Tint(NoticeActionButton, "success");
        NoticeText.Text = message;
        NoticePanel.Visibility = Visibility.Visible;
        ConfirmExitButton.Visibility = confirmExit ? Visibility.Visible : Visibility.Collapsed;
    }
    private void NoticeAction_Click(object sender, RoutedEventArgs e)
    {
        var action = noticeAction;
        NoticePanel.Visibility = Visibility.Collapsed;
        action?.Invoke();
    }
    private void ConfirmExit_Click(object sender, RoutedEventArgs e) => controller?.ExitApplication(true);
    private void DismissNotice_Click(object sender, RoutedEventArgs e) => NoticePanel.Visibility = Visibility.Collapsed;

    private void Website_Click(object sender, RoutedEventArgs e) => TrayContext.OpenUrl(SiteBrowser.Base);
    private void Dashboard_Click(object sender, RoutedEventArgs e) => TrayContext.OpenUrl(SiteBrowser.Base + "/dashboard");

    private async void CheckNow_Click(object sender, RoutedEventArgs e)
    {
        if (controller != null) await controller.CheckNowAsync();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        SaveBounds();
        if (!AllowClose && (controller?.Settings.CloseToTray ?? true))
        {
            e.Cancel = true;
            if (PageHost.Content is AccountView account) account.EndManualSignIn();
            Hide();
            controller?.OnHiddenToTray();
        }
        else if (!AllowClose && controller != null)
        {
            e.Cancel = true;
            Dispatcher.BeginInvoke(() => controller.ExitApplication());
        }
        base.OnClosing(e);
    }

    protected override void OnClosed(EventArgs e)
    {
        base.OnClosed(e);
        statusTimer.Stop();
        boundsTimer.Stop();
        if (!AllowClose) controller?.ExitApplication();
    }

    private void QueueSaveBounds()
    {
        if (!placementReady || !IsVisible || controller == null) return;
        boundsTimer.Stop();
        boundsTimer.Start();
    }

    private void SaveBounds()
    {
        boundsTimer.Stop();
        if (!placementReady || controller == null) return;
        var bounds = WindowPlacement.Capture(this, wasMaximized);
        if (bounds == null) return;
        controller.Settings.WindowBounds = bounds;
        controller.Settings.Save();
    }
}
