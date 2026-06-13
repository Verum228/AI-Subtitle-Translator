using System.Threading.Tasks;
using System.Windows;
using WpfApp1.ViewModels;

namespace WpfApp1
{
    public partial class MainWindow : Window
    {
        public MainWindow()
        {
            InitializeComponent();
            DataContext = new MainViewModel();
        }

        // Этот метод решает ошибку CS1061!
        private async void SendButton_Click(object sender, RoutedEventArgs e)
        {
            var text = InputTextBox.Text;
            if (!string.IsNullOrWhiteSpace(text))
            {
                var vm = (MainViewModel)DataContext;

                // Очищаем поле ввода сразу после отправки
                InputTextBox.Text = string.Empty;

                // Передаем текст во ViewModel для обработки локальной ИИ
                await vm.ProcessTextManualAsync(text);
            }
        }

        private void Window_MouseDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
        {
            if (e.ChangedButton == System.Windows.Input.MouseButton.Left)
                this.DragMove();
        }

        private void CloseButton_Click(object sender, RoutedEventArgs e)
        {
            Application.Current.Shutdown();
        }

        [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Auto)]
        private static extern IntPtr SendMessage(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam);

        [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Auto)]
        public static extern bool ReleaseCapture();

        private void ResizeGrip_MouseDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
        {
            if (e.ChangedButton == System.Windows.Input.MouseButton.Left)
            {
                ReleaseCapture();
                var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
                SendMessage(hwnd, 0x0112, (IntPtr)0xF008, IntPtr.Zero); // 0xF008 = SC_SIZE + WMSZ_BOTTOMRIGHT
                e.Handled = true;
            }
        }
    }
}