using System;
using System.Collections.Generic;

namespace BatteryCheck
{
    sealed class Notice
    {
        public string Kind, Title, Text;
    }

    /// <summary>
    /// Уведомления по делу, только от батареи; каждый тип — не чаще раза в RepeatMinutes:
    /// <list type="bullet">
    /// <item>high — 3 минуты подряд такой расход, что полной батареи не хватит и на полтора часа, — и во время работы;</item>
    /// <item>drain — 10 минут без ввода, а расход больше 1,5 простоя этой машины; виновник — видеокарта, программа или процессор;</item>
    /// <item>gpu — дискретная видеокарта не спит 5 минут без серьёзной нагрузки (игра — не сюрприз);</item>
    /// <item>monitor — внешний монитор на дискретной видеокарте (раз за разряд);</item>
    /// <item>low — заряд 20 % и 10 % с оставшимся временем (по разу за разряд).</item>
    /// </list>
    /// </summary>
    sealed class Notifier
    {
        public const double RepeatMinutes = 30, DrainMinutes = 10, DrainFactor = 1.5, GpuAwakeMinutes = 5, BusyGpuPct = 30;
        public const int HighMinutes = 3;
        public const double HighRuntimeH = 1.5, HighFallbackW = 50, HighMinW = 25;
        static readonly int[] LowThresholds = { 20, 10 };

        sealed class Minute
        {
            public DateTime T;
            public int N, AwakeN;
            public double SumW, SumCpu, SumGpu;
            public bool AllDischarging = true, Input;
        }

        readonly List<Minute> minutes = new List<Minute>();
        readonly Dictionary<string, DateTime> lastShown = new Dictionary<string, DateTime>();
        readonly HashSet<int> lowShown = new HashSet<int>();
        DateTime? gpuAwakeSince;
        bool monitorShown, highShown;

        /// <param name="suppressed">Не уведомлять сейчас (идёт замер экрана); учёт продолжается.</param>
        public Notice Check(Snapshot snap, Baseline baseline, DateTime now, bool suppressed)
        {
            var s = snap.Sample;
            var b = s.Battery;
            Record(s);
            if (!b.Discharging)
            {
                if (b.OnLine) { lowShown.Clear(); monitorShown = highShown = false; }
                gpuAwakeSince = null;
                return null;
            }
            bool awake = s.GpuDState >= 0 && s.GpuDState != 3;
            if (!awake) gpuAwakeSince = null;
            else if (gpuAwakeSince == null) gpuAwakeSince = now;
            if (suppressed) return null;

            // Заряд: порог пересечён — по разу за разряд.
            foreach (int p in LowThresholds)
                if (snap.SocPct <= p && !lowShown.Contains(p))
                {
                    foreach (int q in LowThresholds) if (snap.SocPct <= q) lowShown.Add(q);  // запустились уже на 8 % — одно уведомление, не два
                    return new Notice
                    {
                        Kind = "low",
                        Title = string.Format(L.T("Battery {0:0} %", "Батарея {0:0} %"), snap.SocPct),
                        Text = string.Format(L.T("At the current draw ({0}) ≈ {1} left.", "За поточної витрати ({0}) залишилося ≈ {1}."),
                            Fmt.W(snap.BatteryAvgW), Fmt.Hours(snap.HoursLeft)),
                    };
                }

            // Большой расход — и когда за ноутбуком работают (14.12: 70 Вт, две трети батареи за 44 минуты, и ни одного уведомления).
            // Один раз за эпизод: снова — только если расход успел упасть.
            double highLimit = HighLimit(snap), hw, hcpu, hgpu;
            if (Average(now, HighMinutes, m => true, out hw, out hcpu, out hgpu))
            {
                if (hw < highLimit * 0.7) highShown = false;
                else if (hw >= highLimit && !highShown && CanShow("high", now))
                {
                    highShown = true;
                    lastShown["drain"] = now;
                    if (hgpu >= 5) lastShown["gpu"] = now;  // видеокарта уже названа здесь
                    return Show("high", now, string.Format(L.T("High battery drain: {0}", "Велика витрата батареї: {0}"), Fmt.W(hw)), HighText(snap, hw, hcpu, hgpu));
                }
            }

            if (s.GpuDisabled && CanShow("gpu_disabled", now))
                return Show("gpu_disabled", now, L.T("Discrete GPU is disabled", "Дискретну відеокарту вимкнено"),
                    L.T("Without its driver nothing puts it to sleep, and it may draw more than a sleeping one. Enable it in Device Manager → Display adapters.",
                        "Без драйвера її нікому приспати, і вона може споживати більше, ніж спляча. Увімкніть її в диспетчері пристроїв → Відеоадаптери."));

            if (s.DisplaysOnGpu > 0 && !monitorShown)
            {
                monitorShown = true;
                return Show("monitor", now, L.T("External monitor keeps the GPU awake", "Зовнішній монітор не дає відеокарті заснути"),
                    L.T("It is connected to the discrete GPU, which costs about 5–10 W on battery. Disconnect it or use a port on the integrated graphics.",
                        "Його підключено до дискретної відеокарти, від батареї це близько 5–10 Вт. Відключіть його або підключіть до порту вбудованої графіки."));
            }

            if (gpuAwakeSince != null && (now - gpuAwakeSince.Value).TotalMinutes >= GpuAwakeMinutes && s.DisplaysOnGpu <= 0)
            {
                var wake = ActiveWake(snap);
                if (MaxBusy(wake) < BusyGpuPct && CanShow("gpu", now))
                    return Show("gpu", now, L.T("Discrete GPU is not sleeping", "Дискретна відеокарта не спить"),
                        string.Format(L.T("Awake for {0:0} min on battery ({1} now). {2}", "Не спить {0:0} хв від батареї (зараз {1}). {2}"),
                            (now - gpuAwakeSince.Value).TotalMinutes, Fmt.W(snap.Gpu10W), Holders(snap) ?? Culprit(wake)));
            }

            if (baseline != null && baseline.Valid && CanShow("drain", now))
            {
                double w, awakeShare;
                if (QuietDrain(now, out w, out awakeShare) && w > baseline.TotalW * DrainFactor)
                {
                    string why;
                    if (awakeShare > 0.5) why = L.T("the discrete GPU is awake. ", "дискретна відеокарта не спить. ") + (Holders(snap) ?? Culprit(ActiveWake(snap)));
                    else
                    {
                        var top = TopProcess(snap);
                        why = top != null
                            ? string.Format(L.T("{0} ({1}).", "{0} ({1})."), top.Name, Fmt.W(top.PowerW))
                            : string.Format(L.T("the CPU: {0} vs {1} at idle.", "процесор: {0} проти {1} у простої."), Fmt.W(snap.Cpu10W), Fmt.W(baseline.CpuPkgW));
                    }
                    return Show("drain", now, L.T("Battery is draining faster than usual", "Батарея розряджається швидше, ніж зазвичай"),
                        string.Format(L.T("{0} for {1:0} min while you were away — idle of this laptop is {2}. Likely: {3}",
                                          "{0} протягом {1:0} хв, поки ви не працювали, — простій цього ноутбука {2}. Ймовірно: {3}"),
                            Fmt.W(w), DrainMinutes, Fmt.W(baseline.TotalW), why));
                }
            }
            return null;
        }

        void Record(Sample s)
        {
            var t = new DateTime(s.Time.Year, s.Time.Month, s.Time.Day, s.Time.Hour, s.Time.Minute, 0);
            var m = minutes.Count > 0 ? minutes[minutes.Count - 1] : null;
            if (m == null || m.T != t)
            {
                m = new Minute { T = t };
                minutes.Add(m);
                while (minutes.Count > DrainMinutes + 2) minutes.RemoveAt(0);
            }
            double w = s.DischargeW;
            if (double.IsNaN(w)) { m.AllDischarging = false; return; }
            m.N++;
            m.SumW += w;
            if (!double.IsNaN(s.CpuPkgW)) m.SumCpu += s.CpuPkgW;
            if (!double.IsNaN(s.GpuW)) m.SumGpu += s.GpuW;
            if (s.GpuDState >= 0 && s.GpuDState != 3) m.AwakeN++;
            if (!double.IsNaN(s.IdleS) && s.IdleS < 60) m.Input = true;
        }

        /// <summary>Последние count законченных минут подряд — все от батареи и подходят под условие; иначе null.</summary>
        List<Minute> LastMinutes(DateTime now, int count, Func<Minute, bool> ok)
        {
            var r = new List<Minute>();
            DateTime expect = new DateTime(now.Year, now.Month, now.Day, now.Hour, now.Minute, 0).AddMinutes(-1);
            for (int i = minutes.Count - 1; i >= 0 && r.Count < count; i--)
            {
                var m = minutes[i];
                if (m.T > expect) continue;            // текущая, незаконченная минута
                if (m.T != expect || !m.AllDischarging || m.N < 2 || !ok(m)) return null;
                r.Add(m);
                expect = expect.AddMinutes(-1);
            }
            return r.Count == count ? r : null;
        }

        bool Average(DateTime now, int count, Func<Minute, bool> ok, out double w, out double cpu, out double gpu)
        {
            w = cpu = gpu = 0;
            var last = LastMinutes(now, count, ok);
            if (last == null) return false;
            int n = 0;
            foreach (var m in last) { n += m.N; w += m.SumW; cpu += m.SumCpu; gpu += m.SumGpu; }
            w /= n; cpu /= n; gpu /= n;
            return true;
        }

        /// <summary>Последние DrainMinutes законченных минут подряд — от батареи и без ввода; средний расход и доля времени без сна видеокарты.</summary>
        bool QuietDrain(DateTime now, out double w, out double awakeShare)
        {
            w = awakeShare = 0;
            var last = LastMinutes(now, (int)DrainMinutes, m => !m.Input);
            if (last == null) return false;
            int n = 0, awake = 0;
            foreach (var m in last) { n += m.N; w += m.SumW; awake += m.AwakeN; }
            w /= n;
            awakeShare = (double)awake / n;
            return true;
        }

        static double FullWh(Snapshot snap)
        {
            return snap.Info != null && !snap.Info.IsRelative && snap.Info.FullChargedCapacity > 0 ? snap.Info.FullChargedCapacity / 1000.0 : double.NaN;
        }

        /// <summary>«Большой» расход — для батареи этой ёмкости: полной не хватит на HighRuntimeH часов.</summary>
        static double HighLimit(Snapshot snap)
        {
            double full = FullWh(snap);
            return double.IsNaN(full) ? HighFallbackW : Math.Max(HighMinW, full / HighRuntimeH);
        }

        static string HighText(Snapshot snap, double w, double cpu, double gpu)
        {
            double full = FullWh(snap);
            string text = double.IsNaN(full) ? "" : string.Format(L.T("A full battery would last {0}. ", "Повної батареї вистачить на {0}. "), Fmt.Hours(full / w));
            text += string.Format(L.T("CPU {0}, NVIDIA {1}. ", "Процесор {0}, NVIDIA {1}. "), Fmt.W(cpu), Fmt.W(gpu));
            var top = TopProcess(snap);
            if (top != null && top.PowerW >= 3) text += string.Format(L.T("Most: {0} ({1}).", "Найбільше: {0} ({1})."), top.Name, Fmt.W(top.PowerW));
            else if (gpu >= 5) text += Holders(snap) ?? Culprit(ActiveWake(snap));
            return text;
        }

        static GpuWake ActiveWake(Snapshot snap)
        {
            if (snap.GpuWakes == null) return null;
            for (int i = snap.GpuWakes.Count - 1; i >= 0; i--)
                if (snap.GpuWakes[i].Active) return snap.GpuWakes[i];
            return null;
        }

        static double MaxBusy(GpuWake w)
        {
            double max = 0;
            if (w != null) foreach (var kv in w.Busy) max = Math.Max(max, kv.Value);
            return max;
        }

        static string Culprit(GpuWake w)
        {
            if (w == null || w.Unknown)
                return L.T("No app is loading it: probably a monitoring utility polls it — see “NVIDIA wake-ups”.",
                           "Ніщо її не навантажує: ймовірно, її опитує утиліта-монітор — див. «Пробудження NVIDIA».");
            return L.T("Cause: ", "Причина: ") + w.Cause + ".";
        }

        /// <summary>Кто держит видеокарту без нагрузки (видеопамять на ней), или null.</summary>
        static string Holders(Snapshot snap)
        {
            if (snap.Processes == null) return null;
            ProcessPower top = null;
            foreach (var p in snap.Processes)
                if (p.DgpuMemMB >= 16 && p.GpuPct <= 0 && p.Name != "dwm" && (top == null || p.DgpuMemMB > top.DgpuMemMB)) top = p;
            if (top == null) return null;
            return string.Format(L.T("{0} keeps it awake ({1:0} MB of video memory, no load). Quit it fully — closing the window may leave it running in the tray — or set it to Power saving in Settings → Display → Graphics.",
                                     "Її тримає {0} ({1:0} МБ відеопам'яті, без навантаження). Закрийте програму повністю — після закриття вікна вона може лишатися в треї — або виберіть для неї «Енергозбереження» в Параметрах → Дисплей → Графіка."),
                top.Name, top.DgpuMemMB);
        }

        static ProcessPower TopProcess(Snapshot snap)
        {
            if (snap.Processes == null) return null;
            foreach (var p in snap.Processes)
                if (p.PowerW >= 0.5) return p;  // список уже по убыванию
            return null;
        }

        bool CanShow(string kind, DateTime now)
        {
            DateTime t;
            return !lastShown.TryGetValue(kind, out t) || (now - t).TotalMinutes >= RepeatMinutes;
        }

        Notice Show(string kind, DateTime now, string title, string text)
        {
            lastShown[kind] = now;
            return new Notice { Kind = kind, Title = title, Text = text };
        }
    }
}
