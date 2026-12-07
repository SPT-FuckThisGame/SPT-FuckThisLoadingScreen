using System;
using System.Linq;
using FuckThisLoadingScreen;
using UnityEngine;

/// <summary>
/// The audio internal-call targets resolve in this Unity build, and a clip is never flagged unless the managed getter agrees. The offsets are
/// those of the player's UnityPlayer.dll; the Editor's native layout differs, so here the layout self-check may refuse instead of flagging, and both
/// outcomes must leave the clip consistent.
/// </summary>
internal static class BackgroundClipLoadingValidation
{
    internal static void Run(Action<bool, string> check)
    {
        BackgroundClipLoading.Reset();
        AudioClip clip = null;
        string error = null;
        BackgroundClipLoading.Error = text => error = text;
        try
        {
            var targets = BackgroundClipLoading.Resolve();
            check(targets.Length == 3 && targets.All(t => t.DeclaringType == typeof(AudioSource)), "Play, PlayHelper and PlayOneShotHelper internal calls resolve on AudioSource");

            clip = AudioClip.Create("ftls-background-clip-validation", 4410, 1, 44100, false);
            check(!clip.loadInBackground, "A script-created clip starts without loadInBackground");
            bool eligible = BackgroundClipLoading.Prepare(clip);
            check(eligible == clip.loadInBackground, "Prepare reports eligible exactly when AudioClip.loadInBackground reads the flag: " + error);
            check(eligible ? BackgroundClipLoading.FlaggedClips == 1 && error == null : BackgroundClipLoading.FlaggedClips == 0 && error != null,
                "A flagged clip is counted once; a refused layout switches the feature off with an error");
            check(!BackgroundClipLoading.Prepare(null), "A null clip is not eligible");

            UnityEngine.Object.DestroyImmediate(clip);
            check(!BackgroundClipLoading.Prepare(clip), "A destroyed clip is not eligible and nothing is written through its stale native pointer");
        }
        finally
        {
            if (clip != null)
                UnityEngine.Object.DestroyImmediate(clip);
            BackgroundClipLoading.Reset();
        }
    }
}
