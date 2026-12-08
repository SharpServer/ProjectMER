using HarmonyLib;
using LabApi.Events.Arguments.PlayerEvents;
using LabApi.Events.Handlers;
using ProjectMER.Features.Objects;

namespace ProjectMER.Patches;

[HarmonyPatch(typeof(PlayerEvents), nameof(PlayerEvents.OnSendingVoiceMessage))]
internal static class AcceptedTeleporterVoicePatch
{
    // Observe the final cancellable event after both EXILED and LabAPI sending handlers.
    private static void Postfix(PlayerSendingVoiceMessageEventArgs __0) => TeleporterVoice.OnAcceptedVoice(__0);
}
