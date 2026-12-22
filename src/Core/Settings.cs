using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Web.Script.Serialization;
using Microsoft.Win32;

namespace BatteryCheck
{
    /// <summary>
    /// Настройки в JSON-файле «имя: строка». Запись — через временный файл с заменой, прежняя версия остаётся в *.bak:
    /// сбой посреди записи не портит настройки. Файла нет — import (перенос из реестра); файл и копия не читаются —
    /// испорченный откладывается в *.broken, а не затирается.
    /// </summary>
    sealed class SettingsFile
    {
        readonly string path;
        readonly object sync = new object();
        readonly Dictionary<string, string> values;

        /// <summary>Последняя ошибка чтения или записи; null — всё в порядке.</summary>
        public string Error { get; private set; }

        public SettingsFile(string path, Func<Dictionary<string, string>> import)
        {
            this.path = path;
            string error;
            values = Read(path, out error);
            if (values != null) return;
            if (error != null)
            {
                Error = error;
                try { File.Copy(path, path + ".broken", true); } catch (Exception) { }
            }
            string bakError;
            values = Read(path + ".bak", out bakError);
            if (values == null) values = (import != null ? import() : null) ?? new Dictionary<string, string>();
            if (values.Count > 0) Write();
        }

        /// <summary>Содержимое файла; null — файла нет (error = null) или он не читается (error).</summary>
        public static Dictionary<string, string> Read(string path, out string error)
        {
            error = null;
            if (!File.Exists(path)) return null;
            try
            {
                var d = new JavaScriptSerializer().Deserialize<Dictionary<string, string>>(File.ReadAllText(path, Encoding.UTF8));
                if (d != null) return d;
                error = "empty file";
            }
            catch (Exception e) { error = e.Message; }
            return null;
        }

        public string Get(string name)
        {
            lock (sync)
            {
                string v;
                return values.TryGetValue(name, out v) ? v : null;
            }
        }

        /// <summary>null — удалить значение. На диск — только если что-то изменилось.</summary>
        public void Set(string name, string value)
        {
            lock (sync)
            {
                string old;
                bool had = values.TryGetValue(name, out old);
                if (value == null ? !had : had && old == value) return;
                if (value == null) values.Remove(name);
                else values[name] = value;
                Write();
            }
        }

        void Write()
        {
            try
            {
                // По значению в строке, по алфавиту: файл можно читать и сравнивать глазами.
                var names = new List<string>(values.Keys);
                names.Sort(StringComparer.Ordinal);
                var js = new JavaScriptSerializer();
                var lines = new List<string>();
                foreach (var n in names) lines.Add("  " + js.Serialize(n) + ": " + js.Serialize(values[n]));
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                string tmp = path + ".tmp";
                File.WriteAllText(tmp, "{\r\n" + string.Join(",\r\n", lines) + "\r\n}\r\n", new UTF8Encoding(false));
                if (File.Exists(path)) File.Replace(tmp, path, path + ".bak");
                else File.Move(tmp, path);
                Error = null;
            }
            catch (Exception e) { Error = e.Message; }
        }
    }

    /// <summary>
    /// Настройки и запомненные значения: settings.json рядом с папкой logs. Раньше были в HKCU\Software\BatteryCheck, но
    /// программе, запущенной из приложения Microsoft Store (так запускает её Claude), Windows подставляет отдельную копию
    /// реестра — настройки раздваивались (найдено 22.12). Файл один, кто бы программу ни запустил.
    /// </summary>
    static class Settings
    {
        const string RegistryKey = @"Software\BatteryCheck", MovedTo = "MovedTo";

        /// <summary>Что программа сейчас изменила в Windows. Второй копии программы не переносим: у неё этих изменений нет.</summary>
        static readonly HashSet<string> StateKeys = new HashSet<string>
        {
            "MaxEconomy", "MaxEconomySaved", "Subzero", "SubzeroStopped", "SubzeroPowerOn", "SubzeroPowerSaved", "GpuPrefSaved",
            "ProfileApplied", "ProfilePrevBrightness", "ProfileSetBrightness", "ProfilePrevHz", "ProfileSetHz", "ProfileEffApplied", "PendingBrightness",
        };

        public static readonly string FilePath = Path.GetFullPath(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "..", "settings.json"));
        static readonly Lazy<SettingsFile> file = new Lazy<SettingsFile>(() => new SettingsFile(FilePath, FromRegistry));

        public static string Error { get { return file.Value.Error; } }

        /// <summary>Одноразовый перенос из реестра. Сами значения там остаются — как резервная копия.</summary>
        static Dictionary<string, string> FromRegistry()
        {
            var d = new Dictionary<string, string>();
            try
            {
                using (var k = Registry.CurrentUser.OpenSubKey(RegistryKey, true))
                {
                    if (k == null) return d;
                    string moved = k.GetValue(MovedTo) as string;
                    bool second = moved != null && !string.Equals(moved, FilePath, StringComparison.OrdinalIgnoreCase);
                    foreach (var name in k.GetValueNames())
                        if (name != MovedTo && !(second && StateKeys.Contains(name)))
                            d[name] = Convert.ToString(k.GetValue(name), CultureInfo.InvariantCulture);
                    if (moved == null) k.SetValue(MovedTo, FilePath);
                }
            }
            catch (Exception) { }  // реестр недоступен — начнём с настроек по умолчанию
            return d;
        }

        public static double GetDouble(string name, double fallback)
        {
            string s = file.Value.Get(name);
            double v;
            return s != null && double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out v) ? v : fallback;
        }

        public static string GetString(string name, string fallback) { return file.Value.Get(name) ?? fallback; }

        public static void SetString(string name, string value) { file.Value.Set(name, value ?? ""); }

        /// <summary>NaN — удалить значение.</summary>
        public static void SetDouble(string name, double value)
        {
            file.Value.Set(name, double.IsNaN(value) ? null : value.ToString("R", CultureInfo.InvariantCulture));
        }
    }
}
