using System;
using System.Linq.Expressions;
using System.Reflection;
using HarmonyLib;

namespace FuckThisLoadingScreen
{
    /// <summary>
    /// Lowers EFT's <c>Diz.Jobs.JobScheduler.FrameTicks</c> while a raid runs. The scheduler re-runs its continuation queue each
    /// <c>LateUpdate</c> until <c>FrameTicks / 2</c> has passed, and an async bundle load re-queues its <c>isDone</c> poll on every pass,
    /// so a mid-raid bot spawn spins for the whole budget (4 ms at a 120 FPS game limit) for seconds. With a small value the first pass
    /// still runs every queued continuation up to the budget, but no further passes follow. EFT rewrites <c>FrameTicks</c> when the game
    /// frame limit changes; that value is adopted as the new native one. Main thread only.
    /// </summary>
    internal sealed class RaidJobBudget
    {
        internal static RaidJobBudget Active;

        private readonly Func<bool> _ready;
        private readonly Func<long> _read;
        private readonly Action<long> _write;
        private long _native, _applied;
        private bool _active;

        internal RaidJobBudget(Func<bool> ready, Func<long> read, Action<long> write, Func<bool> inRaid = null)
        {
            _ready = ready;
            _read = read;
            _write = write;
            InRaid = inRaid;
        }

        /// <summary>True while a raid is running (EFT's raid flag and a live GameWorld); null in fixtures.</summary>
        internal Func<bool> InRaid { get; }

        /// <summary>Whether the capped value is currently written to the scheduler.</summary>
        internal bool Applied => _active;

        /// <summary>The scheduler's own <c>FrameTicks</c> that is restored when the cap ends.</summary>
        internal long NativeTicks => _native;

        /// <summary>Scheduler <c>FrameTicks</c> for a per-frame continuation budget: EFT's loop budget is half of <c>FrameTicks</c>.</summary>
        internal static long TicksForBudget(float budgetMs) => (long)(budgetMs * 2 * TimeSpan.TicksPerMillisecond);

        /// <summary>Applies, follows or removes the cap once per frame. A cap at or above the native value leaves the scheduler alone.</summary>
        internal void Pump(bool wanted, long capTicks)
        {
            if (!wanted || capTicks <= 0)
            {
                Restore();
                return;
            }
            if (!_ready())
            {
                _active = false;
                return;
            }
            long current = _read();
            // First application, or EFT wrote a new value over the cap (SetTargetFrameRate after a frame-limit change).
            if (!_active || current != _applied)
                _native = current;
            if (_native <= capTicks)
            {
                if (_active && current == _applied)
                    _write(_native);
                _active = false;
                return;
            }
            if (current != capTicks)
                _write(capTicks);
            _applied = capTicks;
            _active = true;
        }

        /// <summary>Writes the native value back unless something else has replaced the cap since.</summary>
        internal void Restore()
        {
            if (!_active)
                return;
            _active = false;
            if (_ready() && _read() == _applied)
                _write(_native);
        }

        /// <summary>Resolves the scheduler, its singleton and the raid state; throws when any member is missing or has another shape.</summary>
        internal static RaidJobBudget Bind(Func<string, Type> find, Guid module)
        {
            Type scheduler = find("Diz.Jobs.JobScheduler");
            if (scheduler.Module.ModuleVersionId != module)
                throw new NotSupportedException("Unsupported job scheduler module");
            PropertyInfo ticks = AccessTools.DeclaredProperty(scheduler, "FrameTicks");
            if (ticks?.PropertyType != typeof(long) || ticks.GetGetMethod() == null || ticks.GetSetMethod() == null || ticks.GetGetMethod().IsStatic)
                throw new MissingMemberException("Diz.Jobs.JobScheduler.FrameTicks { get; set; } (long) ABI");
            Type singleton = find("Comfort.Common.Singleton`1").MakeGenericType(scheduler);
            MethodInfo instantiated = AccessTools.PropertyGetter(singleton, "Instantiated");
            PropertyInfo instance = AccessTools.Property(singleton, "Instance");
            if (instantiated?.ReturnType != typeof(bool) || instance?.PropertyType != scheduler)
                throw new MissingMemberException("Singleton<JobScheduler>.Instantiated/Instance ABI");

            Expression frameTicks = Expression.Property(Expression.Property(null, instance), ticks);
            ParameterExpression value = Expression.Parameter(typeof(long), "value");
            var read = Expression.Lambda<Func<long>>(frameTicks).Compile();
            var write = Expression.Lambda<Action<long>>(Expression.Assign(frameTicks, value), value).Compile();

            FieldInfo raidFlag = AccessTools.Field(find("EFT.InGameStatus"), "InRaid");
            if (raidFlag == null || !raidFlag.IsStatic || raidFlag.FieldType != typeof(bool))
                throw new MissingFieldException("EFT.InGameStatus.InRaid (static bool) ABI");
            MethodInfo worldInstantiated = AccessTools.PropertyGetter(find("Comfort.Common.Singleton`1").MakeGenericType(find("EFT.GameWorld")), "Instantiated");
            if (worldInstantiated?.ReturnType != typeof(bool))
                throw new MissingMemberException("Singleton<GameWorld>.Instantiated ABI");
            var raid = Expression.Lambda<Func<bool>>(Expression.AndAlso(Expression.Field(null, raidFlag), Expression.Call(worldInstantiated))).Compile();

            return new RaidJobBudget((Func<bool>)Delegate.CreateDelegate(typeof(Func<bool>), instantiated), read, write, raid);
        }
    }
}
