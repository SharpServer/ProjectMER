using System.Collections.Generic;
using CentralAuth;
using LabApi.Events.Arguments.PlayerEvents;
using LabApi.Events.Handlers;
using LabApi.Features.Wrappers;
using MEC;
using PlayerRoles.Voice;
using UnityEngine;
using VoiceChat;
using VoiceChat.Networking;
using VoiceChat.Playbacks;

namespace ProjectMER.Features.Objects;

/// <summary>Distance and gain of an accepted proximity voice stream.</summary>
public readonly struct ProximityVoiceProfile(float maxDistance, float minDistance, float volume)
{
    public float MaxDistance { get; } = maxDistance;
    public float MinDistance { get; } = minDistance;
    public float Volume { get; } = volume;
}

/// <summary>Relays accepted proximity voice across one teleporter link.</summary>
public static class TeleporterVoice
{
    private static readonly ProximityVoiceProfile NativeProfile = new(15f, 2f, 1f);
    private static readonly Dictionary<int, ITeleporter> Endpoints = [];
    private static readonly List<Endpoint> ActiveEndpoints = [];
    private static readonly Dictionary<int, Path> Paths = [];
    private static readonly Dictionary<(uint Speaker, int Exit), Relay> Relays = [];
    private static readonly List<(uint Speaker, int Exit)> ExpiredRelays = [];
    private static readonly bool[] UsedControllerIds = new bool[256];
    private static CoroutineHandle _cleanup;
    private static bool _running;
    private static float _nextErrorLog;

    /// <summary>Resolves enabled proximity voice supplied by a server plugin from its accepted send channel.</summary>
    public static Func<ReferenceHub, VoiceChatChannel, ProximityVoiceProfile?>? CustomProfileProvider { get; set; }

    private static readonly List<int> DestroyedEndpoints = [];

    internal static void Register(ITeleporter endpoint) =>
        Endpoints[endpoint.Transform.GetInstanceID()] = endpoint;

    internal static void PruneDestroyedEndpoints()
    {
        DestroyedEndpoints.Clear();
        foreach (var entry in Endpoints)
        {
            if (entry.Value is UnityEngine.Object unityObj && unityObj == null)
                DestroyedEndpoints.Add(entry.Key);
            else if (entry.Value.Transform == null)
                DestroyedEndpoints.Add(entry.Key);
        }

        foreach (int id in DestroyedEndpoints)
            Endpoints.Remove(id);

        DestroyedEndpoints.Clear();
    }

    internal static void Unregister(ITeleporter endpoint)
    {
        int id = endpoint.Transform.GetInstanceID();
        Endpoints.Remove(id);
        foreach (var key in Relays.Keys)
        {
            if (key.Exit == id)
                ExpiredRelays.Add(key);
        }

        RemoveExpiredRelays();
    }

    internal static void Start()
    {
        _running = true;
        ServerEvents.RoundRestarted += ClearRelays;
        _cleanup = Timing.RunCoroutine(CleanupRelays());
    }

    internal static void Stop()
    {
        _running = false;
        ServerEvents.RoundRestarted -= ClearRelays;
        Timing.KillCoroutines(_cleanup);
        ClearRelays();
    }

    internal static void OnAcceptedVoice(PlayerSendingVoiceMessageEventArgs args)
    {
        if (!_running || Endpoints.Count < 2 || !args.IsAllowed)
            return;

        var message = args.Message;
        var source = message.Speaker;
        if (message.SpeakerNull || !IsReadyClient(source) || args.Player?.IsAlive != true ||
            message.Data == null || message.DataLength <= 0 || message.DataLength > message.Data.Length ||
            source.roleManager.CurrentRole is not IVoiceRole role)
            return;

        try
        {
            var channel = role.VoiceModule.CurrentChannel;
            var custom = CustomProfileProvider?.Invoke(source, channel);
            if (custom == null && channel != VoiceChatChannel.Proximity)
                return;

            var profile = custom ?? NativeProfile;
            if (!(profile.MaxDistance > 0f && profile.MinDistance > 0f && profile.Volume > 0f))
                return;

            RelayVoice(source, message, channel, profile, custom.HasValue);
        }
        catch (Exception ex)
        {
            if (Time.unscaledTime >= _nextErrorLog)
            {
                _nextErrorLog = Time.unscaledTime + 5f;
                Logger.Error($"[TeleporterVoice] {ex}");
            }
        }
        finally
        {
            ActiveEndpoints.Clear();
            Paths.Clear();
        }
    }

    private static void RelayVoice(ReferenceHub source, VoiceMessage message, VoiceChatChannel channel,
        ProximityVoiceProfile profile, bool isCustom)
    {
        Vector3 sourcePosition = source.transform.position;
        foreach (var entry in Endpoints)
        {
            var endpoint = entry.Value;
            if ((endpoint is UnityEngine.Object unityObj && unityObj == null) || endpoint.Transform == null)
                continue;
            if (endpoint.SharesProximityVoice && TeleportHelper.IsTriggerEnabled(endpoint.Trigger))
                ActiveEndpoints.Add(new Endpoint(entry.Key, endpoint, endpoint.Transform.position));
        }

        float maxDistanceSquared = profile.MaxDistance * profile.MaxDistance;
        foreach (var entrance in ActiveEndpoints)
        {
            float distanceSquared = (sourcePosition - entrance.Position).sqrMagnitude;
            if (distanceSquared >= maxDistanceSquared)
                continue;

            float distance = Mathf.Sqrt(distanceSquared);
            foreach (var exit in ActiveEndpoints)
            {
                if (entrance.Id == exit.Id ||
                    (!entrance.Teleporter.LinksTo(exit.Teleporter) && !exit.Teleporter.LinksTo(entrance.Teleporter)))
                    continue;

                if (!Paths.TryGetValue(exit.Id, out var path) || distance < path.EntranceDistance)
                    Paths[exit.Id] = new Path(exit, distance);
            }
        }

        if (Paths.Count == 0)
            return;

        foreach (var listener in ReferenceHub.AllHubs)
        {
            if (listener == source || !IsReadyClient(listener) || Player.Get(listener)?.IsAlive != true)
                continue;

            Vector3 position = listener.transform.position;
            var directChannel = listener.roleManager.CurrentRole is IVoiceRole listenerRole
                ? listenerRole.VoiceModule.ValidateReceive(source, channel)
                : VoiceChatChannel.None;
            if (directChannel is VoiceChatChannel.Intercom or VoiceChatChannel.RoundSummary ||
                ((isCustom || directChannel == VoiceChatChannel.Proximity) &&
                 (position - sourcePosition).sqrMagnitude < maxDistanceSquared))
                continue;

            if (!TryGetShortestPath(position, profile.MaxDistance, out var best))
                continue;

            var speaker = GetRelay(source.netId, best, profile);
            if (speaker != null)
                listener.connectionToClient.Send(new AudioMessage(speaker.ControllerId, message.Data, message.DataLength));
        }
    }

    private static bool TryGetShortestPath(Vector3 listenerPosition, float maxDistance, out Path best)
    {
        best = default;
        float shortest = maxDistance;
        foreach (var path in Paths.Values)
        {
            float distance = path.EntranceDistance + Vector3.Distance(path.Exit.Position, listenerPosition);
            if (distance >= shortest)
                continue;

            best = path;
            shortest = distance;
        }

        return shortest < maxDistance;
    }

    private static SpeakerToy? GetRelay(uint source, Path path, ProximityVoiceProfile profile)
    {
        var key = (source, path.Exit.Id);
        if (!Relays.TryGetValue(key, out var relay) || relay.Speaker.IsDestroyed)
        {
            if (!TryGetControllerId(out byte id))
                return null;

            var speaker = SpeakerToy.Create(path.Exit.Position, networkSpawn: false);
            try
            {
                speaker.ControllerId = id;
                ConfigureSpeaker(speaker, path, profile);
                speaker.Spawn();
                relay = new Relay(speaker);
                Relays[key] = relay;
            }
            catch
            {
                speaker.Destroy();
                throw;
            }
        }
        else
        {
            ConfigureSpeaker(relay.Speaker, path, profile);
        }

        relay.LastFrameTime = Time.unscaledTime;
        return relay.Speaker;
    }

    private static void ConfigureSpeaker(SpeakerToy speaker, Path path, ProximityVoiceProfile profile)
    {
        speaker.IsSpatial = true;
        speaker.MinDistance = Mathf.Min(profile.MinDistance, profile.MaxDistance);
        speaker.MaxDistance = profile.MaxDistance;
        speaker.Volume = profile.Volume * speaker.MinDistance / Mathf.Max(speaker.MinDistance, path.EntranceDistance);
        if (speaker.Base.transform.position != path.Exit.Position)
            speaker.Base.transform.position = path.Exit.Position;
        speaker.Base.NetworkPosition = path.Exit.Position;
    }

    private static bool TryGetControllerId(out byte controllerId)
    {
        // SpeakerToy controller IDs are shared with LabAPI audio and Slafight's live speakers.
        Array.Clear(UsedControllerIds, 0, UsedControllerIds.Length);
        foreach (var speaker in SpeakerToy.List)
            UsedControllerIds[speaker.ControllerId] = true;
        foreach (var playback in SpeakerToyPlaybackBase.AllInstances)
            UsedControllerIds[playback.ControllerId] = true;

        for (int id = 254; id > 0; id--)
        {
            if (UsedControllerIds[id])
                continue;

            controllerId = (byte)id;
            return true;
        }

        controllerId = 0;
        return false;
    }

    private static bool IsReadyClient(ReferenceHub? hub) =>
        hub != null && hub.Mode == ClientInstanceMode.ReadyClient && hub.connectionToClient is { isReady: true };

    private static IEnumerator<float> CleanupRelays()
    {
        while (_running)
        {
            yield return Timing.WaitForSeconds(1f);
            float expiration = Time.unscaledTime - 2f;
            foreach (var entry in Relays)
            {
                if (entry.Value.Speaker.IsDestroyed || entry.Value.LastFrameTime < expiration)
                    ExpiredRelays.Add(entry.Key);
            }

            RemoveExpiredRelays();
        }
    }

    private static void RemoveExpiredRelays()
    {
        foreach (var key in ExpiredRelays)
        {
            var relay = Relays[key];
            Relays.Remove(key);
            if (!relay.Speaker.IsDestroyed)
                relay.Speaker.Destroy();
        }

        ExpiredRelays.Clear();
    }

    private static void ClearRelays()
    {
        ExpiredRelays.AddRange(Relays.Keys);
        RemoveExpiredRelays();
        _nextErrorLog = 0f;
    }

    private readonly record struct Endpoint(int Id, ITeleporter Teleporter, Vector3 Position);
    private readonly record struct Path(Endpoint Exit, float EntranceDistance);

    private sealed class Relay(SpeakerToy speaker)
    {
        public SpeakerToy Speaker { get; } = speaker;
        public float LastFrameTime { get; set; }
    }
}
