using System;
using System.Reflection;
using System.Runtime.InteropServices;
using HarmonyLib;
using UnityEngine;

namespace FuckThisLoadingScreen
{
    /// <summary>
    /// Plays of an audio clip whose data is not loaded yet make Unity load and decode the whole clip on the main thread
    /// (<c>AudioSource::Play</c> → <c>SampleClip::LoadAudioData</c> → FMOD <c>createSound</c>: 1-4 ms per clip). Unity's own switch for
    /// loading in the background is <c>AudioClip.loadInBackground</c>, but it is read-only from C# and set per asset. This feature
    /// writes the native flag (<c>SampleClip+0x5d</c>) of a clip right before it is played, so the load that the play triggers
    /// takes Unity's asynchronous path (<c>FMOD_NONBLOCKING</c>) and the decode runs off the main thread. Prefixes on the three
    /// <c>AudioSource</c> play internal calls cover every managed play entry point; main thread only.
    /// </summary>
    internal static class BackgroundClipLoading
    {
        /// <summary>Native <c>SampleClip</c> byte behind <c>AudioClip.loadInBackground</c>; <c>CalculateFMODMode</c> adds <c>FMOD_NONBLOCKING</c> when set.</summary>
        internal const int LoadInBackgroundOffset = 0x5d;

        /// <summary>Native <c>SampleClip</c> byte behind <c>AudioClip.preloadAudioData</c>; only read, to cross-check the layout.</summary>
        internal const int PreloadAudioDataOffset = 0x5c;

        /// <summary>
        /// Native <c>SampleClip</c> byte that marks a tracked music file. <c>CalculateFMODMode</c> ignores <c>+0x5d</c> for those (it warns
        /// and blocks), so such clips are not touched.
        /// </summary>
        internal const int TrackedMusicOffset = 0x44;

        private const int PlaySite = 0, PlayHelperSite = 1, PlayOneShotSite = 2;
        private const double SummaryIntervalMs = 10000;
        private const long SampleIntervalMs = 2000;

        /// <summary>Receives the periodic debug summary line (set by the plugin; null disables it).</summary>
        internal static Action<string> Summary;

        /// <summary>Receives rate-limited debug lines about plays that hit a clip that was not loaded (set by the plugin).</summary>
        internal static Action<string> Sample;

        /// <summary>Receives the one error when the feature switches itself off.</summary>
        internal static Action<string> Error;

        private static AccessTools.FieldRef<UnityEngine.Object, IntPtr> _cachedPtr;
        private static bool _disabled, _layoutVerified, _writeVerified, _debug;
        private static int _flagged, _trackedMusic;
        private static int _plays, _summaryPlays, _unloadedHits, _loadingHits;
        private static readonly int[] PlaysBySite = new int[3];
        private static long _nextSampleTicks;
        private static double _nextSummaryMs;

        /// <summary>Clips flagged for background loading since the feature started.</summary>
        internal static int FlaggedClips => _flagged;

        /// <summary>
        /// Resolves the reflected field and the three internal-call targets without patching them; throws
        /// <see cref="MissingMethodException"/>/<see cref="MissingFieldException"/> with the full signature when one is absent.
        /// </summary>
        internal static MethodInfo[] Resolve()
        {
            _cachedPtr = AccessTools.FieldRefAccess<UnityEngine.Object, IntPtr>("m_CachedPtr");
            return new[]
            {
                Internal("Play", false, typeof(double)),
                Internal("PlayHelper", true, typeof(AudioSource), typeof(ulong)),
                Internal("PlayOneShotHelper", true, typeof(AudioSource), typeof(AudioClip), typeof(float)),
            };
        }

        /// <summary>Patches the three play internal calls with non-skipping prefixes.</summary>
        internal static void Install(Harmony harmony)
        {
            MethodInfo[] targets = Resolve();
            harmony.Patch(targets[PlaySite], prefix: new HarmonyMethod(typeof(BackgroundClipLoading), nameof(PlayPrefix)));
            harmony.Patch(targets[PlayHelperSite], prefix: new HarmonyMethod(typeof(BackgroundClipLoading), nameof(PlayHelperPrefix)));
            harmony.Patch(targets[PlayOneShotSite], prefix: new HarmonyMethod(typeof(BackgroundClipLoading), nameof(PlayOneShotPrefix)));
        }

        /// <summary>Forgets all state and callbacks (plugin cleanup and fixtures). Flags already written stay on their clips.</summary>
        internal static void Reset()
        {
            Summary = null;
            Sample = null;
            Error = null;
            _cachedPtr = null;
            _disabled = _layoutVerified = _writeVerified = _debug = false;
            _flagged = _trackedMusic = 0;
            _plays = _summaryPlays = _unloadedHits = _loadingHits = 0;
            Array.Clear(PlaysBySite, 0, PlaysBySite.Length);
            _nextSampleTicks = 0;
            _nextSummaryMs = 0;
        }

        /// <summary>
        /// Sets the background-load flag of <paramref name="clip"/> so a load that starts after this call is asynchronous. Returns true when the
        /// clip is eligible, whether the flag was set now or already: a live native clip that is not a tracked music file. A clip that is
        /// already loaded or loading is not affected until its data is loaded again. Allocation-free.
        /// </summary>
        internal static bool Prepare(AudioClip clip)
        {
            if (_disabled || _cachedPtr == null || clip is null)
                return false;
            IntPtr native = _cachedPtr(clip);
            if (native == IntPtr.Zero)
                return false;
            if (!_layoutVerified && !VerifyLayout(clip, native))
                return false;
            if (Marshal.ReadByte(native, TrackedMusicOffset) != 0)
            {
                _trackedMusic++;
                return false;
            }
            if (Marshal.ReadByte(native, LoadInBackgroundOffset) != 0)
                return true;
            Marshal.WriteByte(native, LoadInBackgroundOffset, 1);
            if (!_writeVerified && !VerifyWrite(clip, native))
                return false;
            _flagged++;
            return true;
        }

        /// <summary>
        /// Once per session, on the first clip: the managed <c>loadInBackground</c> and <c>preloadAudioData</c> getters read the two native
        /// bytes, so they must agree with a raw read at the offsets. A disagreement means the native layout differs from the one the offsets
        /// were verified against; the feature then switches itself off before it writes anything.
        /// </summary>
        private static bool VerifyLayout(AudioClip clip, IntPtr native)
        {
            bool background = Marshal.ReadByte(native, LoadInBackgroundOffset) != 0;
            bool preload = Marshal.ReadByte(native, PreloadAudioDataOffset) != 0;
            if (background != clip.loadInBackground || preload != clip.preloadAudioData)
            {
                Disable("the native AudioClip layout does not match the verified offsets (loadInBackground " + background + " vs " + clip.loadInBackground +
                    ", preloadAudioData " + preload + " vs " + clip.preloadAudioData + ")");
                return false;
            }
            _layoutVerified = true;
            return true;
        }

        /// <summary>Once per session, after the first write: the managed getter must now report the flag; otherwise the byte is restored and the feature stops.</summary>
        private static bool VerifyWrite(AudioClip clip, IntPtr native)
        {
            if (!clip.loadInBackground)
            {
                Marshal.WriteByte(native, LoadInBackgroundOffset, 0);
                Disable("writing the native loadInBackground byte did not change AudioClip.loadInBackground");
                return false;
            }
            _writeVerified = true;
            return true;
        }

        private static void Disable(string reason)
        {
            _disabled = true;
            Error?.Invoke("Background clip loading switched itself off: " + reason + ".");
        }

        /// <summary>Per frame from the plugin: follows the debug toggle and writes the periodic summary while plays were seen.</summary>
        internal static void Pump(bool debug, double nowMs)
        {
            _debug = debug;
            if (!debug || _plays == _summaryPlays || nowMs < _nextSummaryMs)
                return;
            _summaryPlays = _plays;
            _nextSummaryMs = nowMs + SummaryIntervalMs;
            Summary?.Invoke("Background clip loading: " + _flagged + " clip(s) flagged, " + _plays + " play(s) seen (AudioSource.Play(double) " + PlaysBySite[PlaySite] +
                ", PlayHelper " + PlaysBySite[PlayHelperSite] + ", PlayOneShotHelper " + PlaysBySite[PlayOneShotSite] + "); at play time " + _unloadedHits +
                " clip(s) Unloaded and " + _loadingHits + " Loading; " + _trackedMusic + " tracked music clip(s) skipped.");
        }

        #region Hooks

        /// <summary>Prefix of the private extern <c>AudioSource.Play(double)</c>, which <c>PlayScheduled</c> and <c>PlayDelayed</c> call.</summary>
        internal static void PlayPrefix(AudioSource __instance, bool __runOriginal)
        {
            if (__runOriginal)
                OnPlay(PlaySite, __instance, null);
        }

        /// <summary>Prefix of the static extern <c>AudioSource.PlayHelper(AudioSource, ulong)</c>, which <c>Play()</c>, <c>Play(ulong)</c> and <c>PlayClipAtPoint</c> call.</summary>
        internal static void PlayHelperPrefix(AudioSource source, bool __runOriginal)
        {
            if (__runOriginal)
                OnPlay(PlayHelperSite, source, null);
        }

        /// <summary>Prefix of the static extern <c>AudioSource.PlayOneShotHelper(AudioSource, AudioClip, float)</c>, which both <c>PlayOneShot</c> overloads call.</summary>
        internal static void PlayOneShotPrefix(AudioClip clip, bool __runOriginal)
        {
            if (__runOriginal)
                OnPlay(PlayOneShotSite, null, clip);
        }

        #endregion

        /// <summary>
        /// Flags the clip of a play. With a <paramref name="source"/> the clip is the source's current one; a null or destroyed source is left
        /// to the original call, which reports it.
        /// </summary>
        private static void OnPlay(int site, AudioSource source, AudioClip clip)
        {
            if (_disabled || _cachedPtr == null)
                return;
            try
            {
                if (source is not null)
                {
                    if (_cachedPtr(source) == IntPtr.Zero)
                        return;
                    clip = source.clip;
                }
                if (clip is null)
                    return;
                Prepare(clip);
                if (_debug)
                    Record(site, clip);
            }
            catch (Exception error)
            {
                // A prefix exception would surface in the game's play call; the play itself does not depend on the flag.
                Disable("unexpected error (" + error.GetType().Name + ": " + error.Message + ")");
            }
        }

        /// <summary>Debug only: counts the play by its load state and, at most every two seconds, describes the clip. Names allocate, so only here.</summary>
        private static void Record(int site, AudioClip clip)
        {
            _plays++;
            PlaysBySite[site]++;
            AudioDataLoadState state = clip.loadState;
            if (state == AudioDataLoadState.Unloaded)
                _unloadedHits++;
            else if (state == AudioDataLoadState.Loading)
                _loadingHits++;
            else
                return;
            long now = System.Diagnostics.Stopwatch.GetTimestamp();
            if (Sample == null || now < _nextSampleTicks)
                return;
            _nextSampleTicks = now + SampleIntervalMs * System.Diagnostics.Stopwatch.Frequency / 1000;
            Sample("Play of a clip that was " + state + ": '" + clip.name + "' " + clip.length.ToString("0.00") + " s, " + clip.channels + " ch, " + clip.frequency +
                " Hz, loadInBackground=" + clip.loadInBackground + ", via " + (site == PlaySite ? "Play(double)" : site == PlayHelperSite ? "PlayHelper" : "PlayOneShotHelper") + ".");
        }

        private static MethodInfo Internal(string name, bool isStatic, params Type[] parameters)
        {
            MethodInfo method = AccessTools.DeclaredMethod(typeof(AudioSource), name, parameters);
            if (method == null || method.IsStatic != isStatic || (method.GetMethodImplementationFlags() & MethodImplAttributes.InternalCall) == 0)
            {
                string signature = (isStatic ? "static extern " : "extern ") + "UnityEngine.AudioSource." + name + "(" + string.Join(", ", Array.ConvertAll(parameters, p => p.FullName)) + ")";
                throw new MissingMethodException(signature);
            }
            return method;
        }
    }
}
