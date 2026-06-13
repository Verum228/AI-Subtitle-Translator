using System;
using System.Windows.Input;
using NHotkey;
using NHotkey.Wpf;

namespace WpfApp1.Services
{
    public static class HotkeyService
    {
        // Метод для быстрой регистрации глобальных сочетаний клавиш в Windows
        public static void Register(string name, Key key, ModifierKeys modifiers, EventHandler<HotkeyEventArgs> handler)
        {
            try
            {
                HotkeyManager.Current.AddOrReplace(name, key, modifiers, handler);
            }
            catch
            {
                // Игнорируем ошибку, если горячая клавиша уже зарегистрирована в системе другим приложением
            }
        }
    }
}