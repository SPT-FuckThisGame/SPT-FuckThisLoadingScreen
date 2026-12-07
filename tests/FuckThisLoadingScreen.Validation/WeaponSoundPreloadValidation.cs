using System;
using System.Collections;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using FuckThisLoadingScreen;
using HarmonyLib;
using UnityEngine;

/// <summary>
/// The installed weapon sound player resolves, and the allocation-free traversal reaches every clip of a synthetic player: the six banks, the
/// additional sounds, the aiming list and the mount bank, skipping missing entries. The Editor's native clip layout differs from the player's, so
/// no load is queued here; that part is covered by <see cref="BackgroundClipLoadingValidation"/> and the in-game run.
/// </summary>
internal static class WeaponSoundPreloadValidation
{
    internal static void Installed(Action<bool, string> check, Func<string, Type> find)
    {
        Type playerType = find("WeaponSoundPlayer");
        var clips = Enumerable.Range(0, 3).Select(i => AudioClip.Create("ftls-weapon-validation-" + i, 4410, 1, 44100, false)).ToArray();
        try
        {
            MethodInfo init = WeaponSoundPreload.Resolve(find, playerType.Module.ModuleVersionId);
            check(init.DeclaringType == playerType && init.GetParameters().Length == 1 && init.GetParameters()[0].ParameterType.FullName == "EFT.BifacialTransform",
                "WeaponSoundPlayer.Init(BifacialTransform) resolves with its reflected sound fields");

            Type bankType = playerType.GetField("Body").FieldType;
            Type varietyType = bankType.GetField("Environments").FieldType.GetElementType();
            Type distanceType = varietyType.GetField("Clips").FieldType.GetElementType();
            object player = RuntimeHelpers.GetUninitializedObject(playerType);

            object Variety(int distance, params AudioClip[] values)
            {
                object variety = Activator.CreateInstance(varietyType);
                var distances = (Array)varietyType.GetField("Clips").GetValue(variety);
                object entry = Activator.CreateInstance(distanceType);
                distanceType.GetField("Clips").SetValue(entry, values);
                distances.SetValue(entry, distance);
                return variety;
            }
            object Bank(params object[] environments)
            {
                object bank = RuntimeHelpers.GetUninitializedObject(bankType);
                Array array = Array.CreateInstance(varietyType, environments.Length);
                for (int i = 0; i < environments.Length; i++)
                    array.SetValue(environments[i], i);
                bankType.GetField("Environments").SetValue(bank, array);
                return bank;
            }

            // Body: 2 clips in the first environment and 1 in the second. TailSilenced: 1. Mount bank: 1. Additional sounds: 2 (a null clip is skipped). Aiming: 2.
            // Shared clip objects are visited once per reference.
            playerType.GetField("Body").SetValue(player, Bank(Variety(0, clips[0], clips[1]), Variety(2, clips[0])));
            playerType.GetField("TailSilenced").SetValue(player, Bank(Variety(0, clips[1])));
            playerType.GetField("_verticalMountSounds", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public).SetValue(player, Bank(Variety(1, clips[2])));

            FieldInfo additional = AccessTools.Field(playerType, "AdditionalSounds");
            Type elementType = additional.FieldType.GetGenericArguments()[0];
            object element = Activator.CreateInstance(elementType);
            elementType.GetField("SoundClips").SetValue(element, new[] { clips[0], null, clips[1] });
            var list = (IList)Activator.CreateInstance(additional.FieldType);
            list.Add(element);
            list.Add(null);
            additional.SetValue(player, list);

            FieldInfo aiming = playerType.GetField("_aimingSoundsBank", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
            object aimingBank = RuntimeHelpers.GetUninitializedObject(aiming.FieldType);
            aiming.FieldType.GetField("Clips").SetValue(aimingBank, new System.Collections.Generic.List<AudioClip> { clips[2], clips[0] });
            aiming.SetValue(player, aimingBank);

            int queued = 0;
            int seen = WeaponSoundPreload.Preload(player, ref queued);
            check(seen == 9, "Preload visits every clip reference of the six banks, additional sounds, aiming and mount banks: " + seen);

            aiming.SetValue(player, null);
            additional.SetValue(player, null);
            seen = WeaponSoundPreload.Preload(player, ref queued);
            check(seen == 5, "Missing aiming bank and additional sounds are skipped: " + seen);
        }
        finally
        {
            foreach (AudioClip clip in clips)
                UnityEngine.Object.DestroyImmediate(clip);
            WeaponSoundPreload.Reset();
        }
    }
}
