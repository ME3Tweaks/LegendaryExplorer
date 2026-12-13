using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace LegendaryExplorer.MainWindow
{
    public partial class LauncherHeader : UserControl
    {
        public LauncherHeader()
        {
            InitializeComponent();
            // Both source PNGs use the same 1584 x 707 wordmark area, offset vertically
            // by four source pixels between the regular and Nightly exports.
#if NIGHTLY || AZURE
            const string file = "Legendary_Explorer_Graphic2_Nightly.png";
            const int top = 49;
            Logo.RenderTransform = new ScaleTransform(0.95, 0.95);
#else
            const string file = "Legendary_Explorer_Graphic2.png";
            const int top = 53;
#endif
            var bitmap = new BitmapImage(new Uri("pack://application:,,,/LegendaryExplorer;component/Resources/Images/" + file));
            var crop = new CroppedBitmap(bitmap, new Int32Rect(126, top, 1584, 707));
            crop.Freeze();
            Logo.Source = crop;
        }

        private void DragHeader(object sender, MouseButtonEventArgs e)
        {
            if (Window.GetWindow(this) is LEXMainWindow window)
                window.DragFromBackground(e);
        }

        private void FocusSearch(object sender, MouseButtonEventArgs e) => SearchBox.Focus();

        private void ShowHelp(object sender, RoutedEventArgs e) => new Help().Show();
        private void ShowSettings(object sender, RoutedEventArgs e) => new SettingsWindow().Show();
        private void ShowAbout(object sender, RoutedEventArgs e) => new About().Show();
    }
}
