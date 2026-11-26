#if VPET_AVALONIA
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
#else
using System.Windows;
using System.Windows.Input;
using System.Windows.Media.Imaging;
#endif

namespace VPetLLM.UI.Windows
{
    public partial class winImagePreview : Window
    {
        public winImagePreview(byte[] imageData)
        {
            InitializeComponent();
            LoadImage(imageData);

            // 在代码中注册 KeyDown 事件以支持 Escape 关闭
#if VPET_AVALONIA
            AddHandler(KeyDownEvent, OnPreviewKeyDown, RoutingStrategies.Tunnel);
            Closed += (_, _) => (ImagePreview.Source as Bitmap)?.Dispose();
#else
            PreviewKeyDown += OnPreviewKeyDown;
#endif
        }

        private void OnPreviewKeyDown(object? sender, KeyEventArgs e)
        {
            if (e.Key == Key.Escape)
            {
                e.Handled = true;
                Close();
            }
        }

        private void LoadImage(byte[] imageData)
        {
            try
            {
                if (imageData is null || imageData.Length == 0)
                {
                    Logger.Log("图像预览: 无图像数据");
                    return;
                }

                using var ms = new MemoryStream(imageData);
#if VPET_AVALONIA
                var bitmap = new Bitmap(ms);
#else
                var bitmap = new BitmapImage();
                bitmap.BeginInit();
                bitmap.CacheOption = BitmapCacheOption.OnLoad;
                bitmap.StreamSource = ms;
                bitmap.EndInit();
                bitmap.Freeze();
#endif

                ImagePreview.Source = bitmap;
            }
            catch (Exception ex)
            {
                Logger.Log($"图像预览加载失败: {ex.Message}");
            }
        }

        private void CloseButton_Click(object sender, RoutedEventArgs e)
        {
            Close();
        }
    }
}
