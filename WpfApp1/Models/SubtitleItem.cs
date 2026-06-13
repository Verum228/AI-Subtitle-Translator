using CommunityToolkit.Mvvm.ComponentModel;

namespace WpfApp1.Models
{
    public partial class SubtitleItem : ObservableObject
    {
        // Оригинальный английский текст
        [ObservableProperty]
        private string _original = string.Empty;

        // Русский перевод
        [ObservableProperty]
        private string _translation = string.Empty;

        // Три варианта ответа на английском
        [ObservableProperty]
        private string _response1 = string.Empty;

        [ObservableProperty]
        private string _response2 = string.Empty;

        [ObservableProperty]
        private string _response3 = string.Empty;
    }
}