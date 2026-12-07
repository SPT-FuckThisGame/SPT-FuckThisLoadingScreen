using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace FuckThisLoadingScreen
{
    /// <summary>
    /// Queues the background load of every sound a weapon can play when its sound player is initialised, so the first shots of a draw do not
    /// meet unloaded clips. Works on top of <see cref="BackgroundClipLoading"/>: a clip is loaded here only when <see cref="BackgroundClipLoading.Prepare"/>
    /// accepted it, which means the native flag is set and its layout self-check has passed. Without it the explicit load would be synchronous and
    /// only move the stall to the weapon draw, so nothing is loaded then. Main thread only.
    /// </summary>
    /// <remarks>
    /// The postfix on <c>WeaponSoundPlayer.Init(BifacialTransform)</c> runs before <c>FirearmController.InitSoundPlayer</c> assigns <c>IsSilenced</c>, so the
    /// silenced and unsilenced banks are both loaded. The game's types are only known at run time, so the traversal reads fields through cached
    /// <see cref="AccessTools.FieldRef{T, F}"/> accessors over <see cref="object"/> and walks arrays through their reference covariance:
    /// no allocation after the postfix is installed.
    /// </remarks>
    internal static class WeaponSoundPreload
    {
        private const double SummaryIntervalMs = 10000;
        private const long SampleIntervalMs = 2000;

        /// <summary>Receives the periodic debug summary line (set by the plugin; null disables it).</summary>
        internal static Action<string> Summary;

        /// <summary>Receives rate-limited debug lines about one weapon's preload (set by the plugin).</summary>
        internal static Action<string> Sample;

        /// <summary>Receives the one error when the feature switches itself off.</summary>
        internal static Action<string> Error;

        /// <summary>The six <c>EFT.SoundBank</c> fields of <c>WeaponSoundPlayer</c>: <c>Body</c>, <c>Tail</c>, <c>Doublet</c> and their silenced variants.</summary>
        private static readonly string[] BankFields = { "Body", "Tail", "Doublet", "BodySilenced", "TailSilenced", "DoubletSilenced" };

        private static AccessTools.FieldRef<object, object>[] _banks;
        private static AccessTools.FieldRef<object, object> _environments, _distances, _bankClips;
        private static AccessTools.FieldRef<object, object> _additionalSounds, _elementClips;
        private static AccessTools.FieldRef<object, object> _aimingBank, _aimingClips, _mountBank;
        private static bool _disabled, _debug;
        private static int _weapons, _clipsSeen, _clipsQueued, _summaryWeapons;
        private static long _nextSampleTicks;
        private static double _nextSummaryMs;

        /// <summary>Weapon sound players initialised since the feature started (counted only while Debug / Logging is on).</summary>
        internal static int Weapons => _weapons;

        /// <summary>Clips whose background load this feature queued since it started.</summary>
        internal static int ClipsQueued => _clipsQueued;

        /// <summary>
        /// Resolves <c>WeaponSoundPlayer.Init(BifacialTransform)</c> and every reflected field, and builds the accessors; throws
        /// <see cref="MissingMethodException"/>/<see cref="MissingFieldException"/> with the full signature when one is absent or has another type.
        /// </summary>
        internal static MethodInfo Resolve(Func<string, Type> find, Guid module)
        {
            Type player = find("WeaponSoundPlayer");
            if (player.Module.ModuleVersionId != module)
                throw new NotSupportedException("Unsupported weapon sound player module");
            Type hierarchy = find("EFT.BifacialTransform");
            MethodInfo init = AccessTools.DeclaredMethod(player, "Init", new[] { hierarchy });
            if (init == null || init.IsStatic || init.ReturnType != typeof(void))
                throw new MissingMethodException("void WeaponSoundPlayer.Init(EFT.BifacialTransform)");

            var banks = new AccessTools.FieldRef<object, object>[BankFields.Length];
            Type bank = null;
            for (int i = 0; i < banks.Length; i++)
            {
                FieldInfo field = Field(player, BankFields[i]);
                bank = bank ?? field.FieldType;
                if (field.FieldType != bank)
                    throw new MissingFieldException(Describe(player, field.Name) + " (expected the same SoundBank type as " + BankFields[0] + ")");
                banks[i] = AccessTools.FieldRefAccess<object, object>(field);
            }

            FieldInfo environments = Field(bank, "Environments");
            FieldInfo distances = Field(environments.FieldType.GetElementType(), "Clips");
            FieldInfo bankClips = Field(distances.FieldType.GetElementType(), "Clips");
            Require(bankClips, typeof(AudioClip[]), bank);

            FieldInfo additional = Field(player, "AdditionalSounds");
            Type element = additional.FieldType.IsGenericType && additional.FieldType.GetGenericTypeDefinition() == typeof(List<>)
                ? additional.FieldType.GetGenericArguments()[0]
                : throw new MissingFieldException(Describe(player, "AdditionalSounds") + " (expected List<SoundElement>)");
            FieldInfo elementClips = Field(element, "SoundClips");
            Require(elementClips, typeof(AudioClip[]), element);

            FieldInfo aiming = Field(player, "_aimingSoundsBank");
            FieldInfo aimingClips = Field(aiming.FieldType, "Clips");
            Require(aimingClips, typeof(List<AudioClip>), aiming.FieldType);
            FieldInfo mount = Field(player, "_verticalMountSounds");
            if (mount.FieldType != bank)
                throw new MissingFieldException(Describe(player, "_verticalMountSounds") + " (expected the SoundBank type)");

            _banks = banks;
            _environments = AccessTools.FieldRefAccess<object, object>(environments);
            _distances = AccessTools.FieldRefAccess<object, object>(distances);
            _bankClips = AccessTools.FieldRefAccess<object, object>(bankClips);
            _additionalSounds = AccessTools.FieldRefAccess<object, object>(additional);
            _elementClips = AccessTools.FieldRefAccess<object, object>(elementClips);
            _aimingBank = AccessTools.FieldRefAccess<object, object>(aiming);
            _aimingClips = AccessTools.FieldRefAccess<object, object>(aimingClips);
            _mountBank = AccessTools.FieldRefAccess<object, object>(mount);
            return init;
        }

        /// <summary>Patches <c>WeaponSoundPlayer.Init(BifacialTransform)</c> with a non-skipping postfix.</summary>
        internal static void Install(Harmony harmony, Func<string, Type> find, Guid module)
        {
            MethodInfo init = Resolve(find, module);
            harmony.Patch(init, postfix: new HarmonyMethod(typeof(WeaponSoundPreload), nameof(InitPostfix)));
        }

        /// <summary>Forgets all state and callbacks (plugin cleanup and fixtures). Clips already queued stay loaded.</summary>
        internal static void Reset()
        {
            Summary = null;
            Sample = null;
            Error = null;
            _banks = null;
            _environments = _distances = _bankClips = _additionalSounds = _elementClips = _aimingBank = _aimingClips = _mountBank = null;
            _disabled = _debug = false;
            _weapons = _clipsSeen = _clipsQueued = _summaryWeapons = 0;
            _nextSampleTicks = 0;
            _nextSummaryMs = 0;
        }

        /// <summary>Per frame from the plugin: follows the debug toggle and writes the periodic summary while weapons were initialised.</summary>
        internal static void Pump(bool debug, double nowMs)
        {
            _debug = debug;
            if (!debug || _weapons == _summaryWeapons || nowMs < _nextSummaryMs)
                return;
            _summaryWeapons = _weapons;
            _nextSummaryMs = nowMs + SummaryIntervalMs;
            Summary?.Invoke("Weapon sound preload: " + _weapons + " weapon sound player(s) initialised, " + _clipsSeen + " clip(s) seen, " + _clipsQueued + " queued for background loading.");
        }

        /// <summary>Postfix of <c>WeaponSoundPlayer.Init(BifacialTransform)</c>; does nothing when an earlier prefix skipped the original.</summary>
        internal static void InitPostfix(object __instance, bool __runOriginal)
        {
            if (!__runOriginal || _disabled || _banks == null)
                return;
            try
            {
                int queued = 0;
                int seen = Preload(__instance, ref queued);
                if (_debug)
                    Record(__instance, seen, queued);
            }
            catch (Exception error)
            {
                // A postfix exception would surface in the game's weapon setup; the preload is an optimisation only.
                _disabled = true;
                Error?.Invoke("Weapon sound preload switched itself off: unexpected error (" + error.GetType().Name + ": " + error.Message + ").");
            }
        }

        /// <summary>
        /// Visits every clip of a weapon sound player (six banks, additional sounds, aiming and mount sounds) and queues the background load of the
        /// ones that are not loaded. Returns the number of clips visited; <paramref name="queued"/> receives the number of loads queued here.
        /// </summary>
        internal static int Preload(object player, ref int queued)
        {
            int seen = 0;
            for (int i = 0; i < _banks.Length; i++)
                seen += Bank(_banks[i](player), ref queued);
            seen += Bank(_mountBank(player), ref queued);

            if (_additionalSounds(player) is IList sounds)
            {
                for (int i = 0; i < sounds.Count; i++)
                {
                    object element = sounds[i];
                    if (element != null)
                        seen += Clips(_elementClips(element) as AudioClip[], ref queued);
                }
            }

            object aiming = _aimingBank(player);
            if (aiming != null && _aimingClips(aiming) is List<AudioClip> aimingClips)
            {
                for (int i = 0; i < aimingClips.Count; i++)
                    seen += Clip(aimingClips[i], ref queued);
            }
            return seen;
        }

        /// <summary>Walks <c>SoundBank.Environments[i].Clips[j].Clips[k]</c>. The element types are classes, so their arrays are readable as <c>object[]</c>.</summary>
        private static int Bank(object bank, ref int queued)
        {
            if (bank == null || !(_environments(bank) is object[] environments))
                return 0;
            int seen = 0;
            for (int i = 0; i < environments.Length; i++)
            {
                if (environments[i] == null || !(_distances(environments[i]) is object[] distances))
                    continue;
                for (int j = 0; j < distances.Length; j++)
                {
                    if (distances[j] != null)
                        seen += Clips(_bankClips(distances[j]) as AudioClip[], ref queued);
                }
            }
            return seen;
        }

        private static int Clips(AudioClip[] clips, ref int queued)
        {
            if (clips == null)
                return 0;
            int seen = 0;
            for (int i = 0; i < clips.Length; i++)
                seen += Clip(clips[i], ref queued);
            return seen;
        }

        /// <summary>
        /// A clip that is eligible for background loading and not loaded or loading yet gets its load queued; the flag makes that load asynchronous, exactly as
        /// the first play of the clip would trigger it (<c>AudioSource::Play</c> calls the same native <c>SampleClip::LoadAudioData</c>).
        /// </summary>
        private static int Clip(AudioClip clip, ref int queued)
        {
            if (clip is null)
                return 0;
            if (BackgroundClipLoading.Prepare(clip) && clip.loadState == AudioDataLoadState.Unloaded)
            {
                clip.LoadAudioData();
                queued++;
            }
            return 1;
        }

        /// <summary>Debug only: counts the weapon and, at most every two seconds, describes it. The name allocates, so only here.</summary>
        private static void Record(object player, int seen, int queued)
        {
            _weapons++;
            _clipsSeen += seen;
            _clipsQueued += queued;
            long now = System.Diagnostics.Stopwatch.GetTimestamp();
            if (Sample == null || now < _nextSampleTicks)
                return;
            _nextSampleTicks = now + SampleIntervalMs * System.Diagnostics.Stopwatch.Frequency / 1000;
            string name = player is UnityEngine.Object component ? component.name : player.GetType().Name;
            Sample("Weapon sound preload: '" + name + "' has " + seen + " clip(s), " + queued + " newly queued for background loading (" + _weapons + " weapon(s), " +
                _clipsQueued + " clip(s) queued so far).");
        }

        private static FieldInfo Field(Type type, string name)
        {
            FieldInfo field = AccessTools.Field(type, name);
            if (field == null || field.IsStatic)
                throw new MissingFieldException(Describe(type, name));
            return field;
        }

        private static void Require(FieldInfo field, Type expected, Type owner)
        {
            if (field.FieldType != expected)
                throw new MissingFieldException(Describe(owner, field.Name) + " (expected " + expected + ", found " + field.FieldType + ")");
        }

        private static string Describe(Type type, string name) => type.FullName + "." + name;
    }
}
