using System.Windows;
using System.Windows.Input;
using LivePlayerWin.Player;

namespace LivePlayerWin;

public partial class MainWindow : Window
{
    private MpvController? _mpv;
    private bool _isMuted;
    private bool _isFullscreen;
    private WindowStyle _savedWindowStyle;
    private WindowState _savedWindowState;
    private ResizeMode _savedResizeMode;

    public MainWindow()
    {
        InitializeComponent();
    }

    private void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        try
        {
            _mpv = new MpvController();
            _mpv.Initialize(VideoHost.Handle);
            _mpv.SetVolume(VolumeSlider.Value);
            StatusText.Text = "المحرك جاهز (d3d11va / gpu-next) — أدخل رابط البث المباشر.";
        }
        catch (DllNotFoundException)
        {
            _mpv = null;
            StatusText.Text = "خطأ: ملف libmpv-2.dll غير موجود بجانب LivePlayerWin.exe.";
        }
        catch (Exception ex)
        {
            _mpv?.Dispose();
            _mpv = null;
            StatusText.Text = $"خطأ في التهيئة: {ex.Message}";
        }
    }

    private void MainWindow_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        // إغلاق libmpv قبل تدمير نافذة HwndHost لتجنب تعليق تعريف AMD أثناء الخروج
        _mpv?.Dispose();
        _mpv = null;
    }

    private void PlayButton_Click(object sender, RoutedEventArgs e)
    {
        PlayStream();
    }

    private void UrlTextBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            PlayStream();
        }
    }

    private void PlayStream()
    {
        if (_mpv is null || !_mpv.IsInitialized)
        {
            StatusText.Text = "محرك التشغيل غير جاهز.";
            return;
        }

        try
        {
            _mpv.Play(UrlTextBox.Text);
            StatusText.Text = "تم إرسال رابط البث إلى libmpv...";
        }
        catch (Exception ex)
        {
            StatusText.Text = $"تعذّر التشغيل: {ex.Message}";
        }
    }

    private void StopButton_Click(object sender, RoutedEventArgs e)
    {
        _mpv?.Stop();
        StatusText.Text = "تم إيقاف البث.";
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
    }

    private void ToggleFullscreen()
    {
        if (!_isFullscreen)
        {
            _savedWindowStyle = WindowStyle;
            _savedWindowState = WindowState;
            _savedResizeMode = ResizeMode;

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
            ResizeMode = _savedResizeMode;
            WindowStyle = _savedWindowStyle;
            WindowState = _savedWindowState;
            _isFullscreen = false;
        }
    }
}
