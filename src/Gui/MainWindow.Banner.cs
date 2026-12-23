using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;

namespace BatteryCheck
{
    /// <summary>
    /// Полоса под заголовком — одно дело, которое может сделать только пользователь; дел нет — полосы нет. По важности:
    /// настройки не сохраняются; Subzero сброшен перезагрузкой; в Eco/Subzero видеокарту держат программы, которым нужен
    /// перезапуск; предложение автозапуска.
    /// </summary>
    sealed partial class MainWindow
    {
        Border banner;
        TextBlock bannerText;
        StackPanel bannerButtons;
        string bannerKey;         // что показано: кнопки пересоздаются, только когда дело сменилось
        string holdersDismissed;  // скрытый пользователем список программ; изменился — показать снова
        List<GpuHolder> gpuHolders;

        UIElement BuildBanner()
        {
            banner = new Border { CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1), Padding = new Thickness(16, 8, 10, 8), Margin = new Thickness(0, 0, 0, 12), Visibility = Visibility.Collapsed };
            banner.SetResourceReference(Border.BackgroundProperty, Keys.Surface);
            banner.SetResourceReference(Border.BorderBrushProperty, Keys.Warning);
            var dp = new DockPanel();
            bannerButtons = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(16, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
            DockPanel.SetDock(bannerButtons, Dock.Right);
            dp.Children.Add(bannerButtons);
            bannerText = Label("", 13, FontWeights.Normal, Keys.Text);
            bannerText.TextWrapping = TextWrapping.Wrap;
            bannerText.VerticalAlignment = VerticalAlignment.Center;
            dp.Children.Add(bannerText);
            banner.Child = dp;
            bannerKey = null;  // смена языка: разметка новая — заполнить заново
            return banner;
        }

        void SetGpuHolders(List<GpuHolder> list)
        {
            gpuHolders = list != null && list.Count > 0 ? list : null;
            if (gpuHolders == null) holdersDismissed = null;
        }

        static string HoldersKey(List<GpuHolder> list)
        {
            var names = new List<string>();
            foreach (var h in list) names.Add(h.Name + (h.Ignores ? "!" : ""));
            names.Sort(StringComparer.OrdinalIgnoreCase);
            return "gpu:" + string.Join("|", names);
        }

        void UpdateBanner()
        {
            if (banner == null) return;
            if (Settings.Error != null)
                ShowBanner("settings", string.Format(L.T("Settings are not being saved to {0}: {1}", "Налаштування не зберігаються у {0}: {1}"), Settings.FilePath, Settings.Error));
            else if (subzeroLost)
                ShowBanner("subzero", L.T("After the restart the services stopped by Subzero are running again, so the mode is Eco now.",
                                          "Після перезавантаження служби, зупинені Subzero, знову працюють, тож режим тепер Eco."),
                    BannerButton(L.T("Turn on Subzero", "Увімкнути Subzero"), () => { SetMode(ModeSubzero); UpdateBanner(); }),
                    BannerButton(L.T("Stay in Eco", "Лишити Eco"), () => { subzeroLost = false; UpdateBanner(); }));
            else if (gpuHolders != null && lastSnap != null && lastSnap.Sample.GpuDState == 0 && HoldersKey(gpuHolders) != holdersDismissed)
            {
                string key = HoldersKey(gpuHolders);
                ShowBanner(key, HoldersText(), BannerButton(L.T("Hide", "Сховати"), () => { holdersDismissed = key; UpdateBanner(); }));
            }
            else if (Settings.GetDouble("AutostartAsked", 0) == 0 && !Autostart.Enabled)
                ShowBanner("autostart", L.T("Battery Check warns about high drain and applies Eco only while it is running. Start it together with Windows, in the tray?",
                                            "Battery Check попереджає про велику витрату і застосовує Eco, лише поки працює. Запускати її разом з Windows, у треї?"),
                    BannerButton(L.T("Start with Windows", "Запускати разом з Windows"), () => AnswerAutostart(true)),
                    BannerButton(L.T("No, thanks", "Ні, дякую"), () => AnswerAutostart(false)));
            else ShowBanner(null, null);
        }

        string HoldersText()
        {
            var restart = new List<string>();
            var close = new List<string>();
            foreach (var h in gpuHolders) (h.Ignores ? close : restart).Add(string.Format(L.T("{0} ({1:0} MB)", "{0} ({1:0} МБ)"), h.Name, h.MemMB));
            string text = string.Format(L.T("The NVIDIA GPU cannot sleep ({0} now).", "Відеокарта NVIDIA не може заснути (зараз {0})."), Fmt.W(lastSnap.Gpu10W));
            if (restart.Count > 0)
                text += string.Format(L.T(" Restart to move to the integrated graphics: {0}.", " Перезапустіть, щоб перейти на вбудовану графіку: {0}."), string.Join(", ", restart));
            if (close.Count > 0)
                text += string.Format(L.T(" Stays on NVIDIA even after a restart, close it when you can: {0}.", " Лишається на NVIDIA навіть після перезапуску, закрийте, коли зможете: {0}."), string.Join(", ", close));
            return text;
        }

        void AnswerAutostart(bool yes)
        {
            try { if (yes) Autostart.Enabled = true; }
            catch (Exception e) { ShowNote(L.T("Could not turn on autostart: ", "Не вдалося ввімкнути автозапуск: ") + e.Message); return; }
            Settings.SetDouble("AutostartAsked", 1);
            UpdateBanner();
        }

        static FlatButton BannerButton(string text, Action click)
        {
            var b = new FlatButton(text) { Margin = new Thickness(6, 0, 0, 0) };
            b.Click += click;
            return b;
        }

        void ShowBanner(string key, string text, params FlatButton[] buttons)
        {
            banner.Visibility = key != null ? Visibility.Visible : Visibility.Collapsed;
            if (text != null) bannerText.Text = text;  // числа в тексте обновляются и без смены дела
            if (key == bannerKey) return;
            bannerKey = key;
            bannerButtons.Children.Clear();
            foreach (var b in buttons) bannerButtons.Children.Add(b);
        }

        /// <summary>Когда запущен самый старый процесс с этим именем; null — неизвестно (нет прав или уже закрыт).</summary>
        static DateTime? OldestStart(string name)
        {
            DateTime? oldest = null;
            foreach (var p in Process.GetProcessesByName(name))
                using (p)
                    try { if (oldest == null || p.StartTime < oldest.Value) oldest = p.StartTime; }
                    catch (Exception) { }
            return oldest;
        }
    }
}
