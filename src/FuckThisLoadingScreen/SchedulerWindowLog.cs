using System;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using HarmonyLib;

namespace FuckThisLoadingScreen
{
    /// <summary>
    /// Debug measurement for <see cref="RaidJobBudget"/>: collects EFT's per-frame job scheduler time and frame time, and summarises
    /// each busy window (a bot or item bundle load) in one line. A window opens on the first frame with at least <see cref="BusyMs"/>
    /// of scheduler time and closes after <see cref="QuietFrames"/> quiet frames. Steady state does not allocate; only the summary does.
    /// </summary>
    internal sealed class SchedulerWindowLog
    {
        internal const float BusyMs = 0.5f;
        internal const int QuietFrames = 30, MinBusyFrames = 10, BaselineFrames = 120, Capacity = 8192;

        internal static SchedulerWindowLog Active;
        internal static Func<bool> Enabled;
        internal static Action<string> Write;

        private readonly float[] _scheduler = new float[Capacity], _frame = new float[Capacity], _sorted = new float[Capacity];
        private readonly float[] _baseline = new float[BaselineFrames];
        private int _baselineCount, _baselineNext, _count, _busy, _quiet;
        private float _baselineMs;
        private bool _open, _cappedAny, _cappedAll;

        /// <summary>Records one frame; returns the window summary on the frame the window closes, otherwise null.</summary>
        internal string Frame(float schedulerMs, float frameMs, bool capped)
        {
            bool busy = schedulerMs >= BusyMs;
            if (!_open)
            {
                if (!busy)
                {
                    _baseline[_baselineNext] = frameMs;
                    _baselineNext = (_baselineNext + 1) % BaselineFrames;
                    _baselineCount = Math.Min(_baselineCount + 1, BaselineFrames);
                    return null;
                }
                _baselineMs = Average(_baseline, _baselineCount);
                _count = _busy = _quiet = 0;
                _cappedAny = false;
                _cappedAll = true;
                _open = true;
            }
            _scheduler[_count] = schedulerMs;
            _frame[_count] = frameMs;
            _count++;
            if (busy)
            {
                _busy++;
                _quiet = 0;
            }
            else
                _quiet++;
            _cappedAny |= capped;
            _cappedAll &= capped;
            if (_quiet < QuietFrames && _count < Capacity)
                return null;
            _open = false;
            return _busy < MinBusyFrames ? null : Summary(_count - _quiet);
        }

        /// <summary>Drops an open window and the baseline (logging turned off).</summary>
        internal void Reset()
        {
            _open = false;
            _baselineCount = _baselineNext = 0;
        }

        private string Summary(int frames)
        {
            float seconds = 0;
            for (int i = 0; i < frames; i++)
                seconds += _frame[i];
            string cap = _cappedAll ? "on" : _cappedAny ? "mixed" : "off";
            return string.Format(CultureInfo.InvariantCulture,
                "Job scheduler busy window: cap {0}, {1} frames ({2:F1} s), {3} busy; scheduler ms/frame avg {4:F2} p95 {5:F2} max {6:F2}; " +
                "frame ms avg {7:F1} p95 {8:F1}, {9:F1} before the window",
                cap, frames, seconds / 1000, _busy, Average(_scheduler, frames), Percentile(_scheduler, frames, 0.95f), Percentile(_scheduler, frames, 1f),
                Average(_frame, frames), Percentile(_frame, frames, 0.95f), _baselineMs);
        }

        private static float Average(float[] values, int count)
        {
            if (count == 0)
                return 0;
            float sum = 0;
            for (int i = 0; i < count; i++)
                sum += values[i];
            return sum / count;
        }

        private float Percentile(float[] values, int count, float fraction)
        {
            if (count == 0)
                return 0;
            Array.Copy(values, _sorted, count);
            Array.Sort(_sorted, 0, count);
            return _sorted[Math.Min(count - 1, (int)Math.Ceiling(fraction * count) - 1)];
        }

        /// <summary>Times <c>Diz.Jobs.JobScheduler.LateUpdate</c>, where EFT runs its continuation queue once per frame.</summary>
        internal static void Install(Harmony harmony, Func<string, Type> find, Guid module)
        {
            Type scheduler = find("Diz.Jobs.JobScheduler");
            if (scheduler.Module.ModuleVersionId != module)
                throw new NotSupportedException("Unsupported job scheduler module");
            MethodInfo lateUpdate = AccessTools.DeclaredMethod(scheduler, "LateUpdate", Type.EmptyTypes);
            if (lateUpdate == null || lateUpdate.IsStatic || lateUpdate.ReturnType != typeof(void))
                throw new MissingMethodException("void Diz.Jobs.JobScheduler.LateUpdate() ABI");
            harmony.Patch(lateUpdate, new HarmonyMethod(typeof(SchedulerWindowLog), nameof(LateUpdatePrefix)) { priority = Priority.First },
                new HarmonyMethod(typeof(SchedulerWindowLog), nameof(LateUpdatePostfix)) { priority = Priority.Last });
        }

        internal static void LateUpdatePrefix(out long __state) => __state = Stopwatch.GetTimestamp();

        internal static void LateUpdatePostfix(long __state)
        {
            SchedulerWindowLog log = Active;
            if (log == null)
                return;
            if (Enabled == null || !Enabled())
            {
                log.Reset();
                return;
            }
            float schedulerMs = (float)((Stopwatch.GetTimestamp() - __state) * 1000.0 / Stopwatch.Frequency);
            string summary = log.Frame(schedulerMs, UnityEngine.Time.unscaledDeltaTime * 1000f, RaidJobBudget.Active?.Applied == true);
            if (summary != null)
                Write?.Invoke(summary);
        }
    }
}
