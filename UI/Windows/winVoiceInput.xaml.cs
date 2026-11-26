#if VPET_AVALONIA
using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
#else
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
#endif
using VPetLLM.Utils.Localization;

namespace VPetLLM.UI.Windows
{
    public partial class winVoiceInput : Window
    {
        private readonly VPetLLM _plugin;
        private readonly UtilsASRService _asrService;
        private bool _isRecording;
        private CancellationTokenSource? _cancellationTokenSource;
        private bool _isQuickDisplayMode;
        private string? _recognizedText;
        private bool _isCancelled = false;  // 防止重复取消

        public event EventHandler<string>? TranscriptionCompleted;
        public event EventHandler? RecordingStopped;

        // 公开IsRecording属性供外部检查
        public bool IsRecording => _isRecording;

#if VPET_AVALONIA
        private static Dispatcher UiDispatcher => Dispatcher.UIThread;
#else
        private System.Windows.Threading.Dispatcher UiDispatcher => Dispatcher;
#endif

        public winVoiceInput(VPetLLM plugin, bool quickDisplayMode = false)
        {
            InitializeComponent();
            _plugin = plugin;
            _asrService = new UtilsASRService(_plugin.Settings);
            _isQuickDisplayMode = quickDisplayMode;
            _cancellationTokenSource = new CancellationTokenSource();

            // 订阅 ASR 服务事件
            _asrService.RecordingStarted += OnRecordingStarted;
            _asrService.RecordingStopped += OnRecordingStopped;
            _asrService.TranscriptionCompleted += OnTranscriptionCompleted;
            _asrService.TranscriptionError += OnTranscriptionError;

#if VPET_AVALONIA
            Opened += (s, e) =>
#else
            Loaded += (s, e) =>
#endif
            {
                // 窗口加载后定位到屏幕底部中央
                PositionWindowAtBottomCenter();

                // 自动开始录音
                if (_plugin.Settings.ASR.IsEnabled)
                {
                    StartRecording();
                }
            };

            // 监听窗口关闭事件，立即熔断任务
            Closing += (s, e) =>
            {
                CancelAllOperations();
            };
        }

        /// <summary>
        /// 将窗口定位到屏幕底部中央
        /// </summary>
        private void PositionWindowAtBottomCenter()
        {
            try
            {
                // 获取工作区域（排除任务栏）
#if VPET_AVALONIA
                var screen = Screens.Primary;
                if (screen is null) return;
                var workArea = screen.WorkingArea;
                var x = workArea.X + (workArea.Width - Bounds.Width * screen.Scaling) / 2;
                var y = workArea.Bottom - (Bounds.Height + 20) * screen.Scaling;
                Position = new PixelPoint((int)Math.Round(x), (int)Math.Round(y));
                Logger.Log($"VoiceInput: Positioned at ({Position.X}, {Position.Y})");
#else
                var workArea = SystemParameters.WorkArea;

                // 计算窗口位置
                // X: 屏幕中央
                Left = workArea.Left + (workArea.Width - ActualWidth) / 2;

                // Y: 屏幕底部，留出一些边距
                Top = workArea.Bottom - ActualHeight - 20;

                Logger.Log($"VoiceInput: Positioned at ({Left:F0}, {Top:F0})");
#endif
            }
            catch (Exception ex)
            {
                Logger.Log($"VoiceInput: Error positioning window: {ex.Message}");
            }
        }

        /// <summary>
        /// 处理气泡框拖动
        /// </summary>
#if VPET_AVALONIA
        private void BubbleContainer_MouseLeftButtonDown(object? sender, PointerPressedEventArgs e)
        {
            for (var control = e.Source as Visual; control is not null && control != BubbleContainer; control = control.GetVisualParent())
            {
                if (control is Button or TextBox) return;
            }
            if (e.GetCurrentPoint(this).Properties.PointerUpdateKind == PointerUpdateKind.LeftButtonPressed)
#else
        private void BubbleContainer_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ChangedButton == MouseButton.Left)
#endif
            {
                try
                {
#if VPET_AVALONIA
                    BeginMoveDrag(e);
#else
                    DragMove();
#endif
                }
                catch (Exception ex)
                {
                    // DragMove 可能在某些情况下抛出异常，忽略即可
                    Logger.Log($"VoiceInput: DragMove error: {ex.Message}");
                }
            }
        }

        /// <summary>
        /// 立即熔断所有正在进行的操作
        /// </summary>
        private void CancelAllOperations()
        {
            // 防止重复调用
            if (_isCancelled)
            {
                return;
            }

            _isCancelled = true;

            try
            {
                Logger.Log("VoiceInput: Cancelling all operations...");

                // 取消所有异步操作
                _cancellationTokenSource?.Cancel();

                // 停止录音
                if (_isRecording)
                {
                    _asrService?.StopRecording();
                    _isRecording = false;
                }

                Logger.Log("VoiceInput: All operations cancelled");
            }
            catch (Exception ex)
            {
                Logger.Log($"VoiceInput: Error cancelling operations: {ex.Message}");
            }
        }

        private void RecordButton_Click(object sender, RoutedEventArgs e)
        {
            if (_isRecording)
            {
                StopRecording();
            }
            else
            {
                StartRecording();
            }
        }

        private void CancelButton_Click(object sender, RoutedEventArgs e)
        {
            // 立即熔断所有操作
            CancelAllOperations();
            Close();
        }

        private void ConfirmButton_Click(object sender, RoutedEventArgs e)
        {
            // 获取用户编辑后的文本
            var editedText = TranscriptionTextBox.Text?.Trim();

            if (!string.IsNullOrEmpty(editedText))
            {
                // 触发事件
                TranscriptionCompleted?.Invoke(this, editedText);
            }

            Close();
        }

        private void StartRecording()
        {
            try
            {
                // 检查是否已取消
                if (_cancellationTokenSource?.IsCancellationRequested == true)
                {
                    return;
                }

                _asrService.StartRecording();
            }
            catch (Exception ex)
            {
                Logger.Log($"VoiceInput: Error starting recording: {ex.Message}");
#if VPET_AVALONIA
                _plugin.Host.ShowMessage($"启动录音失败: {ex.Message}", "错误");
#else
                MessageBox.Show($"启动录音失败: {ex.Message}", "错误", MessageBoxButton.OK, MessageBoxImage.Error);
#endif
            }
        }

        public void StopRecording()
        {
            try
            {
                _asrService.StopRecording();
            }
            catch (Exception ex)
            {
                Logger.Log($"VoiceInput: Error stopping recording: {ex.Message}");
#if VPET_AVALONIA
                _plugin.Host.ShowMessage($"停止录音失败: {ex.Message}", "错误");
#else
                MessageBox.Show($"停止录音失败: {ex.Message}", "错误", MessageBoxButton.OK, MessageBoxImage.Error);
#endif
            }
        }

        private void OnRecordingStarted(object? sender, EventArgs e)
        {
            UiDispatcher.Invoke(() =>
            {
                // 检查是否已取消
                if (_cancellationTokenSource?.IsCancellationRequested == true)
                {
                    return;
                }

                _isRecording = true;
                RecordButton.Content = LanguageHelper.Get("VoiceInput.StopRecording", _plugin.Settings.Language) ?? "停止录音";
                StatusText.Text = LanguageHelper.Get("VoiceInput.Recording", _plugin.Settings.Language) ?? "正在录音...";
                StatusHint.Text = LanguageHelper.Get("VoiceInput.RecordingHint", _plugin.Settings.Language) ?? "再次点击停止录音";

                // 显示录音动画
#if VPET_AVALONIA
                RecordingPulse.IsVisible = true;
#else
                RecordingPulse.Visibility = Visibility.Visible;
#endif
                StartPulseAnimation();
            });
        }

        private void OnRecordingStopped(object? sender, EventArgs e)
        {
            UiDispatcher.Invoke(() =>
            {
                // 检查是否已取消
                if (_cancellationTokenSource?.IsCancellationRequested == true)
                {
                    return;
                }

                _isRecording = false;
                RecordButton.Content = LanguageHelper.Get("VoiceInput.StartRecording", _plugin.Settings.Language) ?? "开始录音";
                StatusText.Text = LanguageHelper.Get("VoiceInput.Processing", _plugin.Settings.Language) ?? "正在处理...";
                StatusHint.Text = "";

                // 停止录音动画
#if VPET_AVALONIA
                RecordingPulse.IsVisible = false;
#else
                RecordingPulse.Visibility = Visibility.Collapsed;
#endif
                StopPulseAnimation();

                // 触发录音停止事件
                RecordingStopped?.Invoke(this, EventArgs.Empty);
            });
        }

        private void OnTranscriptionCompleted(object? sender, string transcription)
        {
            UiDispatcher.Invoke(async () =>
            {
                // 检查是否已取消
                if (_cancellationTokenSource?.IsCancellationRequested == true)
                {
                    return;
                }

                Logger.Log($"VoiceInput: Transcription completed: {transcription}");
                _recognizedText = transcription;

                // 立即返回模式（快速显示）
                if (_isQuickDisplayMode || _plugin.Settings.ASR.AutoSend)
                {
                    await ShowQuickDisplay(transcription);
                }
                else
                {
                    // 可编辑模式
                    ShowEditableTranscription(transcription);
                }
            });
        }

        /// <summary>
        /// 显示可编辑的转录结果
        /// </summary>
        private void ShowEditableTranscription(string transcription)
        {
#if VPET_AVALONIA
            RecordingPanel.IsVisible = false;
#else
            RecordingPanel.Visibility = Visibility.Collapsed;
#endif
#if VPET_AVALONIA
            TranscriptionPanel.IsVisible = true;
#else
            TranscriptionPanel.Visibility = Visibility.Visible;
#endif
            TranscriptionTextBox.Text = transcription;
            TranscriptionTextBox.Focus();
            TranscriptionTextBox.SelectAll();
        }

        /// <summary>
        /// 快速显示模式：显示气泡框并自动消失
        /// </summary>
        private async Task ShowQuickDisplay(string transcription)
        {
#if VPET_AVALONIA
            RecordingPanel.IsVisible = false;
#else
            RecordingPanel.Visibility = Visibility.Collapsed;
#endif
#if VPET_AVALONIA
            QuickDisplayPanel.IsVisible = true;
#else
            QuickDisplayPanel.Visibility = Visibility.Visible;
#endif
            QuickDisplayText.Text = transcription;

            // 触发事件
            TranscriptionCompleted?.Invoke(this, transcription);

            // 根据文字长度计算阅读时间（每个字约 0.3 秒，最少 2 秒，最多 8 秒）
            int charCount = transcription.Length;
            double readingTime = Math.Max(2, Math.Min(8, charCount * 0.3));

            Logger.Log($"VoiceInput: Quick display for {readingTime:F1} seconds");

            try
            {
                // 等待阅读时间
                await Task.Delay(TimeSpan.FromSeconds(readingTime), _cancellationTokenSource.Token);

                // 渐变消失动画
#if VPET_AVALONIA
                var fadeOut = new Animation
                {
                    Duration = TimeSpan.FromSeconds(0.3),
                    Easing = new CubicEaseIn(),
                    Children =
                    {
                        new KeyFrame { Cue = new Cue(0), Setters = { new Setter(OpacityProperty, 1.0) } },
                        new KeyFrame { Cue = new Cue(1), Setters = { new Setter(OpacityProperty, 0.0) } }
                    }
                };
                var token = _cancellationTokenSource.Token;
                await fadeOut.RunAsync(BubbleContainer, token);
                if (!token.IsCancellationRequested) Close();
#else
                var fadeOut = new DoubleAnimation
                {
                    From = 1.0,
                    To = 0.0,
                    Duration = TimeSpan.FromSeconds(0.3),
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn }
                };

                fadeOut.Completed += (s, e) =>
                {
                    Close();
                };

                BubbleContainer.BeginAnimation(OpacityProperty, fadeOut);
#endif
            }
            catch (TaskCanceledException)
            {
                // 任务被取消，直接关闭
                Logger.Log("VoiceInput: Quick display cancelled");
            }
        }

        private void OnTranscriptionError(object? sender, Exception error)
        {
            UiDispatcher.Invoke(() =>
            {
                // 检查是否已取消
                if (_cancellationTokenSource?.IsCancellationRequested == true)
                {
                    return;
                }

                var errorMessage = error?.Message ?? "未知错误";
                Logger.Log($"VoiceInput: Transcription error: {errorMessage}");
                StatusText.Text = $"错误: {errorMessage}";
                StatusHint.Text = "";
#if VPET_AVALONIA
                _plugin.Host.ShowMessage(errorMessage, "语音识别错误");
#else
                MessageBox.Show(errorMessage, "语音识别错误", MessageBoxButton.OK, MessageBoxImage.Error);
#endif
            });
        }

        private void StartPulseAnimation()
        {
#if VPET_AVALONIA
            RecordingPulse.Classes.Add("recording");
#else
            var scaleAnimation = new DoubleAnimation
            {
                From = 1.0,
                To = 1.3,
                Duration = TimeSpan.FromSeconds(0.8),
                AutoReverse = true,
                RepeatBehavior = RepeatBehavior.Forever
            };

            var opacityAnimation = new DoubleAnimation
            {
                From = 1.0,
                To = 0.3,
                Duration = TimeSpan.FromSeconds(0.8),
                AutoReverse = true,
                RepeatBehavior = RepeatBehavior.Forever
            };

            PulseTransform.BeginAnimation(ScaleTransform.ScaleXProperty, scaleAnimation);
            PulseTransform.BeginAnimation(ScaleTransform.ScaleYProperty, scaleAnimation);
            RecordingPulse.BeginAnimation(OpacityProperty, opacityAnimation);
#endif
        }

        private void StopPulseAnimation()
        {
#if VPET_AVALONIA
            RecordingPulse.Classes.Remove("recording");
#else
            PulseTransform.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            PulseTransform.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            RecordingPulse.BeginAnimation(OpacityProperty, null);
#endif
        }

        protected override void OnClosed(EventArgs e)
        {
            base.OnClosed(e);

            // 清理资源
            _cancellationTokenSource?.Dispose();
            _asrService?.Dispose();
        }
    }
}
