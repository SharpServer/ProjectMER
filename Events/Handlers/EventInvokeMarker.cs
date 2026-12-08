using LabApi.Events;
using ProjectMER.Events.Arguments;

namespace ProjectMER.Events.Handlers;

public static class EventInvokeMarker
{
    public static LabEvent<EventInvokeMarkerInvokedEventArgs> Invoked = new();

    internal static void OnInvoked(EventInvokeMarkerInvokedEventArgs ev) => Invoked.Invoke(ev);
}
