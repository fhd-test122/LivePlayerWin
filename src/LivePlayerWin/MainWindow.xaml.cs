using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using LivePlayerWin.Player;
using LivePlayerWin.Services;

namespace LivePlayerWin;

public partial class MainWindow : Window
{
    private const int ChannelDisplayBatchSize = 300;

    private static readonly SolidColorBrush GreenBrush = CreateFrozenBrush(0x22, 0xC5, 0x5E);
    private static readonly SolidColorBrush AmberBrush = CreateFrozenBrush(0xFB, 0xBF, 0x24);
    private static readonly SolidColorBrush RedBrush = CreateFrozenBrush(0xEF, 0x44, 0x44);
    private static readonly SolidColorBrush PurpleBrush = CreateFrozenBrush(0xA7, 0x8B, 0xFA);

    private readonly XtreamService _xtreamService = new();
    private readonly DispatcherTimer _searchDebounceTimer;
    private readonly DispatcherTimer _statsTimer;

    private MpvController? _mpv;
    private XtreamCredentials? _activeCredentials;
    private List<XtreamChannel> _allChannels = [];
    private List<XtreamChannel> _filteredChannels = [];
    private int _displayedChannelCount;
    private CancellationTokenSource? _xtreamCts;
    private int _filterVersion;
    private bool _suppressCategorySelection;
    private bool _statsUpdateRunning;
    private long _lastDroppedFrames;

    private bool _isMuted;
    private bool _isFullscreen;
    private bool _sidebarVisibleBeforeFullscreen = true;
    private WindowStyle _savedWindowStyle;
    private WindowState _savedWindowState;
    private ResizeMode _savedResizeMode;

    public MainWindow()
    {
        InitializeComponent();

        _searchDebounceTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(180)
        };
        _searchDebounceTimer.Tick += SearchDebounceTimer_Tick;

        _statsTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(1)
        };
        _statsTimer.Tick += StatsTimer_Tick;
    }

    private static SolidColorBrush CreateFrozenBrush(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    private void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        LoadSavedXtreamCredentials();

        try
        {
            _mpv = new MpvController();
            _mpv.StatusChanged += Mpv_StatusChanged;
            _mpv.Initialize(VideoHost.Handle);
            _mpv.SetVolume(VolumeSlider.Value);
            _mpv.ApplyUpscalePreset(GetSelectedUpscalePreset());
            _mpv.ApplyFrameBoost(GetSelectedFrameBoostMode(), SmartBypassCheckBox.IsChecked == true);
            _statsTimer.Start();

            StatusText.Text = "المحرك جاهز (d3d11va / gpu-next) — اختر قناة وجرّب أوضاع 4K ورفع الفريمات.";
        }
        catch (DllNotFoundException)
        {
            _mpv = null;
            StatusText.Text = "خطأ: ملف libmpv-2.dll غير موجود بجانب LivePlayerWin.exe.";
        }
        catch (Exception ex)
        {
            if (_mpv is not null)
            {
                _mpv.StatusChanged -= Mpv_StatusChanged;
                _mpv.Dispose();
                _mpv = null;
            }

            StatusText.Text = $"خطأ في التهيئة: {ex.Message}";
        }
    }

    private void MainWindow_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        _searchDebounceTimer.Stop();
        _statsTimer.Stop();

        _xtreamCts?.Cancel();
        _xtreamCts?.Dispose();
        _xtreamCts = null;

        if (_mpv is not null)
        {
            _mpv.StatusChanged -= Mpv_StatusChanged;
            _mpv.Dispose();
            _mpv = null;
        }
    }

    private void Mpv_StatusChanged(string message)
    {
        Dispatcher.BeginInvoke(() => StatusText.Text = message);
    }

    private async void StatsTimer_Tick(object? sender, EventArgs e)
    {
        if (_statsUpdateRunning || _mpv is null || !_mpv.IsInitialized)
        {
            return;
        }

        _statsUpdateRunning = true;
        try
        {
            var mpv = _mpv;
            var stats = await Task.Run(mpv.GetLiveStats);
            UpdateStatsDisplay(stats);
        }
        catch
        {
            // تجاهل أي خطأ مؤقت أثناء إغلاق المحرك
        }
        finally
        {
            _statsUpdateRunning = false;
        }
    }

    private void UpdateStatsDisplay(PlaybackStats stats)
    {
        if (!stats.IsPlaying)
        {
            StatsResolutionText.Text = "-- → --";
            StatsFpsText.Text = "--";
            StatsBitrateText.Text = "--";
            StatsHwDecText.Text = "--";
            StatsHwDecText.Foreground = PurpleBrush;
            StatsShaderText.Text = stats.ActiveShaderName;
            StatsDroppedText.Text = "0";
            StatsDroppedText.Foreground = GreenBrush;
            _lastDroppedFrames = 0;
            return;
        }

        StatsResolutionText.Text = stats.OutputWidth > 0 && stats.OutputHeight > 0
            ? $"{stats.SourceWidth}x{stats.SourceHeight} → {stats.OutputWidth}x{stats.OutputHeight}"
            : $"{stats.SourceWidth}x{stats.SourceHeight}";

        var srcFps = stats.SourceFps > 0
            ? Math.Round(stats.SourceFps, 1).ToString(CultureInfo.InvariantCulture)
            : "--";
        var dispFps = stats.DisplayFps > 0
            ? Math.Round(stats.DisplayFps, 0).ToString(CultureInfo.InvariantCulture)
            : "--";

        if (stats.IsSmartBypassTriggered)
        {
            StatsFpsText.Text = $"{srcFps}fps (تجاوز ذكي • شاشة {dispFps}Hz)";
        }
        else if (stats.IsInterpolationActive)
        {
            StatsFpsText.Text = $"{srcFps} → {dispFps}fps (تنعيم مفعّل)";
        }
        else
        {
            StatsFpsText.Text = $"{srcFps}fps (شاشة {dispFps}Hz)";
        }

        if (stats.VideoBitrateKbps >= 1000)
        {
            StatsBitrateText.Text =
                $"{(stats.VideoBitrateKbps / 1000.0).ToString("0.00", CultureInfo.InvariantCulture)} Mbps";
        }
        else if (stats.VideoBitrateKbps > 0)
        {
            StatsBitrateText.Text =
                $"{Math.Round(stats.VideoBitrateKbps).ToString("N0", CultureInfo.InvariantCulture)} kbps";
        }
        else
        {
            StatsBitrateText.Text = "--";
        }

        StatsHwDecText.Text = stats.HwDecCurrent;
        StatsHwDecText.Foreground = string.Equals(stats.HwDecCurrent, "CPU", StringComparison.OrdinalIgnoreCase)
            ? AmberBrush
            : PurpleBrush;

        StatsShaderText.Text = stats.ActiveShaderName;

        var delta = stats.DroppedFrames >= _lastDroppedFrames
            ? stats.DroppedFrames - _lastDroppedFrames
            : 0;
        _lastDroppedFrames = stats.DroppedFrames;

        StatsDroppedText.Text = delta > 0
            ? $"{stats.DroppedFrames:N0} (+{delta}/ث)"
            : $"{stats.DroppedFrames:N0}";

        if (delta >= 3)
        {
            StatsDroppedText.Foreground = RedBrush;
        }
        else if (delta > 0)
        {
            StatsDroppedText.Foreground = AmberBrush;
        }
        else
        {
            StatsDroppedText.Foreground = GreenBrush;
        }
    }

    private UpscalePreset GetSelectedUpscalePreset()
    {
        if (UpscaleComboBox.SelectedItem is ComboBoxItem item &&
            item.Tag is string tag &&
            int.TryParse(tag, out var value) &&
            Enum.IsDefined(typeof(UpscalePreset), value))
        {
            return (UpscalePreset)value;
        }

        return UpscalePreset.Original;
    }

    private FrameBoostMode GetSelectedFrameBoostMode()
    {
        if (FrameBoostComboBox.SelectedItem is ComboBoxItem item &&
            item.Tag is string tag &&
            int.TryParse(tag, out var value) &&
            Enum.IsDefined(typeof(FrameBoostMode), value))
        {
            return (FrameBoostMode)value;
        }

        return FrameBoostMode.Off;
    }

    private void UpscaleComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded || _mpv is null || !_mpv.IsInitialized)
        {
            return;
        }

        StatusText.Text = _mpv.ApplyUpscalePreset(GetSelectedUpscalePreset());
    }

    private void QuickCompareButton_Click(object sender, RoutedEventArgs e)
    {
        CycleUpscalePreset();
    }

    private void CycleUpscalePreset()
    {
        if (UpscaleComboBox.Items.Count == 0)
        {
            return;
        }

        UpscaleComboBox.SelectedIndex = (UpscaleComboBox.SelectedIndex + 1) % UpscaleComboBox.Items.Count;
    }

    private void CycleFrameBoostMode()
    {
        if (FrameBoostComboBox.Items.Count == 0)
        {
            return;
        }

        FrameBoostComboBox.SelectedIndex = (FrameBoostComboBox.SelectedIndex + 1) % FrameBoostComboBox.Items.Count;
    }

    private void FrameBoostComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        ApplyCurrentFrameBoost();
    }

    private void SmartBypassCheckBox_Changed(object sender, RoutedEventArgs e)
    {
        ApplyCurrentFrameBoost();
    }

    private void ApplyCurrentFrameBoost()
    {
        if (!IsLoaded || _mpv is null || !_mpv.IsInitialized)
        {
            return;
        }

        var mode = GetSelectedFrameBoostMode();
        var smartBypass = SmartBypassCheckBox.IsChecked == true;
        StatusText.Text = _mpv.ApplyFrameBoost(mode, smartBypass);
    }

    private void LoadSavedXtreamCredentials()
    {
        var saved = _xtreamService.LoadSavedCredentials();
        if (saved is null)
        {
            return;
        }

        ServerUrlTextBox.Text = saved.ServerUrl;
        UsernameTextBox.Text = saved.Username;
        PasswordBox.Password = saved.Password;
        FormatComboBox.SelectedIndex = string.Equals(saved.OutputFormat, "m3u8", StringComparison.OrdinalIgnoreCase)
            ? 1
            : 0;

        XtreamInfoText.Text = "تم استرجاع بيانات Xtream المحفوظة — اضغط اتصال لجلب القنوات.";
    }

    private string GetSelectedOutputFormat()
    {
        if (FormatComboBox.SelectedItem is ComboBoxItem item &&
            item.Tag is string tag &&
            !string.IsNullOrWhiteSpace(tag))
        {
            return XtreamService.NormalizeFormat(tag);
        }

        return "ts";
    }

    private async void ConnectXtreamButton_Click(object sender, RoutedEventArgs e)
    {
        var credentials = new XtreamCredentials
        {
            ServerUrl = XtreamService.NormalizeServerUrl(ServerUrlTextBox.Text),
            Username = UsernameTextBox.Text.Trim(),
            Password = PasswordBox.Password.Trim(),
            OutputFormat = GetSelectedOutputFormat()
        };

        if (string.IsNullOrWhiteSpace(credentials.ServerUrl) ||
            string.IsNullOrWhiteSpace(credentials.Username) ||
            string.IsNullOrWhiteSpace(credentials.Password))
        {
            XtreamInfoText.Text = "أدخل رابط السيرفر واسم المستخدم وكلمة المرور أولاً.";
            return;
        }

        _xtreamCts?.Cancel();
        _xtreamCts?.Dispose();
        _xtreamCts = new CancellationTokenSource();
        var token = _xtreamCts.Token;

        ConnectXtreamButton.IsEnabled = false;
        ConnectXtreamButton.Content = "جاري الاتصال وجلب القنوات...";
        XtreamInfoText.Text = "جاري التحقق من الاشتراك وتحميل القنوات المباشرة...";
        StatusText.Text = "جاري الاتصال بسيرفر Xtream Codes...";

        try
        {
            var result = await _xtreamService.LoadLiveChannelsAsync(credentials, token);

            _activeCredentials = credentials;
            _allChannels = result.Channels;
            _xtreamService.SaveCredentials(credentials);

            _suppressCategorySelection = true;
            try
            {
                CategoryComboBox.ItemsSource = result.Categories;
                CategoryComboBox.SelectedIndex = result.Categories.Count > 0 ? 0 : -1;
            }
            finally
            {
                _suppressCategorySelection = false;
            }

            XtreamInfoText.Text =
                $"متصل ({result.AccountStatus}) • الانتهاء: {result.ExpirationText} • {result.Channels.Count:N0} قناة";
            XtreamLoginExpander.IsExpanded = false;
            StatusText.Text = $"تم تحميل {result.Channels.Count:N0} قناة مباشرة — انقر مرتين على أي قناة للتشغيل.";

            await ApplyChannelFilterAsync();
        }
        catch (OperationCanceledException)
        {
            // تم إلغاء الطلب
        }
        catch (Exception ex)
        {
            XtreamInfoText.Text = $"فشل الاتصال: {ex.Message}";
            StatusText.Text = $"خطأ Xtream: {ex.Message}";
        }
        finally
        {
            ConnectXtreamButton.IsEnabled = true;
            ConnectXtreamButton.Content = "اتصال وجلب القنوات المباشرة";
        }
    }

    private void FormatComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded || _activeCredentials is null)
        {
            return;
        }

        _activeCredentials.OutputFormat = GetSelectedOutputFormat();
        _xtreamService.SaveCredentials(_activeCredentials);
        StatusText.Text = $"تم تغيير صيغة البث إلى {_activeCredentials.OutputFormat.ToUpperInvariant()}.";
    }

    private async void CategoryComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded || _suppressCategorySelection)
        {
            return;
        }

        await ApplyChannelFilterAsync();
    }

    private void SearchTextBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!IsLoaded)
        {
            return;
        }

        _searchDebounceTimer.Stop();
        _searchDebounceTimer.Start();
    }

    private async void SearchDebounceTimer_Tick(object? sender, EventArgs e)
    {
        _searchDebounceTimer.Stop();
        await ApplyChannelFilterAsync();
    }

    private async Task ApplyChannelFilterAsync()
    {
        var version = Interlocked.Increment(ref _filterVersion);
        var channelsSnapshot = _allChannels;
        var selectedCategoryId = (CategoryComboBox.SelectedItem as XtreamCategory)?.CategoryId
                                 ?? XtreamService.AllCategoryId;
        var query = SearchTextBox.Text.Trim();

        var filtered = await Task.Run(() =>
        {
            if (channelsSnapshot.Count == 0)
            {
                return new List<XtreamChannel>();
            }

            var filterByCategory = selectedCategoryId != XtreamService.AllCategoryId;
            var filterByQuery = !string.IsNullOrEmpty(query);

            if (!filterByCategory && !filterByQuery)
            {
                return channelsSnapshot;
            }

            var list = new List<XtreamChannel>(Math.Min(channelsSnapshot.Count, 1024));
            foreach (var ch in channelsSnapshot)
            {
                if (filterByCategory && !string.Equals(ch.CategoryId, selectedCategoryId, StringComparison.Ordinal))
                {
                    continue;
                }

                if (filterByQuery && !ch.Name.Contains(query, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                list.Add(ch);
            }

            return list;
        });

        if (version != _filterVersion)
        {
            return;
        }

        _filteredChannels = filtered;
        _displayedChannelCount = Math.Min(ChannelDisplayBatchSize, _filteredChannels.Count);
        UpdateDisplayedChannels();
    }

    private void UpdateDisplayedChannels()
    {
        var visible = _filteredChannels.Take(_displayedChannelCount).ToList();
        ChannelsListBox.ItemsSource = visible;

        if (_filteredChannels.Count > _displayedChannelCount)
        {
            var remaining = _filteredChannels.Count - _displayedChannelCount;
            var nextBatch = Math.Min(ChannelDisplayBatchSize, remaining);
            ChannelsCountText.Text =
                $"عرض {_displayedChannelCount:N0} من {_filteredChannels.Count:N0} قناة — اختر مجموعة أو ابحث";
            LoadMoreChannelsButton.Content = $"عرض {nextBatch:N0} قناة إضافية (المتبقي {remaining:N0})";
            LoadMoreChannelsButton.Visibility = Visibility.Visible;
        }
        else
        {
            ChannelsCountText.Text = $"القنوات: {_filteredChannels.Count:N0} — انقر مرتين على القناة للتشغيل";
            LoadMoreChannelsButton.Visibility = Visibility.Collapsed;
        }
    }

    private void LoadMoreChannelsButton_Click(object sender, RoutedEventArgs e)
    {
        _displayedChannelCount = Math.Min(
            _displayedChannelCount + ChannelDisplayBatchSize,
            _filteredChannels.Count);
        UpdateDisplayedChannels();
    }

    private void ChannelsListBox_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        PlaySelectedXtreamChannel();
    }

    private void ChannelsListBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            PlaySelectedXtreamChannel();
            e.Handled = true;
        }
    }

    private void PlaySelectedXtreamChannel()
    {
        if (_mpv is null || !_mpv.IsInitialized)
        {
            StatusText.Text = "محرك التشغيل غير جاهز.";
            return;
        }

        if (_activeCredentials is null || ChannelsListBox.SelectedItem is not XtreamChannel channel)
        {
            return;
        }

        try
        {
            _lastDroppedFrames = 0;
            _activeCredentials.OutputFormat = GetSelectedOutputFormat();
            var streamUrl = XtreamService.BuildLiveStreamUrl(_activeCredentials, channel.StreamId);
            _mpv.Play(streamUrl, channel.Name);
        }
        catch (Exception ex)
        {
            StatusText.Text = $"تعذّر تشغيل القناة: {ex.Message}";
        }
    }

    private void PlayButton_Click(object sender, RoutedEventArgs e)
    {
        PlayDirectStream();
    }

    private void UrlTextBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            PlayDirectStream();
        }
    }

    private void PlayDirectStream()
    {
        if (_mpv is null || !_mpv.IsInitialized)
        {
            StatusText.Text = "محرك التشغيل غير جاهز.";
            return;
        }

        try
        {
            _lastDroppedFrames = 0;
            _mpv.Play(UrlTextBox.Text);
        }
        catch (Exception ex)
        {
            StatusText.Text = $"تعذّر التشغيل: {ex.Message}";
        }
    }

    private void StopButton_Click(object sender, RoutedEventArgs e)
    {
        _lastDroppedFrames = 0;
        _mpv?.Stop();
    }

    private void MuteButton_Click(object sender, RoutedEventArgs e)
    {
        _isMuted = !_isMuted;
        _mpv?.SetMute(_isMuted);
        MuteButton.Content = _isMuted ? "إلغاء الكتم" : "كتم";
    }

    private void VolumeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (VolumeText is not null)
        {
            VolumeText.Text = $"{Math.Round(e.NewValue)}%";
        }

        _mpv?.SetVolume(e.NewValue);
    }

    private void ToggleSidebarButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isFullscreen)
        {
            return;
        }

        var isCurrentlyVisible = SidebarPanel.Visibility == Visibility.Visible;
        SidebarPanel.Visibility = isCurrentlyVisible ? Visibility.Collapsed : Visibility.Visible;
        ToggleSidebarButton.Content = isCurrentlyVisible ? "إظهار القائمة" : "إخفاء القائمة";
    }

    private void FullscreenButton_Click(object sender, RoutedEventArgs e)
    {
        ToggleFullscreen();
    }

    private void MainWindow_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        var isAltEnter = e.Key == Key.System
                         && e.SystemKey == Key.Enter
                         && (Keyboard.Modifiers & ModifierKeys.Alt) == ModifierKeys.Alt;

        if (e.Key == Key.F11 || isAltEnter)
        {
            ToggleFullscreen();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape && _isFullscreen)
        {
            ToggleFullscreen();
            e.Handled = true;
        }
        else if (e.Key == Key.F6)
        {
            CycleUpscalePreset();
            e.Handled = true;
        }
        else if (e.Key == Key.F7)
        {
            CycleFrameBoostMode();
            e.Handled = true;
        }
        else if (e.Key == Key.F8)
        {
            ControlBar.Visibility = ControlBar.Visibility == Visibility.Visible
                ? Visibility.Collapsed
                : Visibility.Visible;
            e.Handled = true;
        }
    }

    private void ToggleFullscreen()
    {
        if (!_isFullscreen)
        {
            _savedWindowStyle = WindowStyle;
            _savedWindowState = WindowState;
            _savedResizeMode = ResizeMode;
            _sidebarVisibleBeforeFullscreen = SidebarPanel.Visibility == Visibility.Visible;

            SidebarPanel.Visibility = Visibility.Collapsed;
            ControlBar.Visibility = Visibility.Collapsed;
            WindowStyle = WindowStyle.None;
            ResizeMode = ResizeMode.NoResize;
            // التبديل إلى Normal ثم Maximized يضمن تغطية الشاشة الحالية (الخارجية) بما فيها شريط المهام
            WindowState = WindowState.Normal;
            WindowState = WindowState.Maximized;
            _isFullscreen = true;
        }
        else
        {
            ControlBar.Visibility = Visibility.Visible;
            SidebarPanel.Visibility = _sidebarVisibleBeforeFullscreen ? Visibility.Visible : Visibility.Collapsed;
            ToggleSidebarButton.Content = _sidebarVisibleBeforeFullscreen ? "إخفاء القائمة" : "إظهار القائمة";
            ResizeMode = _savedResizeMode;
            WindowStyle = _savedWindowStyle;
            WindowState = _savedWindowState;
            _isFullscreen = false;
        }
    }
}
