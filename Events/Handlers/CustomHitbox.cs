using LabApi.Events;
using ProjectMER.Events.Arguments;

namespace ProjectMER.Events.Handlers;

public static class CustomHitbox
{
    public static LabEvent<CustomHitboxDamagingEventArgs> Damaging = new();
    public static LabEvent<CustomHitboxDamagedEventArgs> Damaged = new();
    public static LabEvent<CustomHitboxDiedEventArgs> Died = new();

    internal static void OnDamaging(CustomHitboxDamagingEventArgs ev) => Damaging.Invoke(ev);
    internal static void OnDamaged(CustomHitboxDamagedEventArgs ev) => Damaged.Invoke(ev);
    internal static void OnDied(CustomHitboxDiedEventArgs ev) => Died.Invoke(ev);
}
