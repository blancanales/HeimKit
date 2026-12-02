using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using HeimKit.Core.World;
using UnityEngine;

namespace HeimKit.Core.Native;
// Both command sources address the original record and use the same native owner RPC.
internal static class TameOrders
{
    internal static readonly string[] Adults =
    {
        "Wolf",
        "Boar",
        "Lox",
        "Asksvin",
        "Hen",
        "Moose"
    };
    private static readonly HashSet<int> AdultIds = new(Array.ConvertAll(Adults, s => s.GetStableHashCode()));
    internal static readonly int Wolf = "Wolf".GetStableHashCode();
    internal static string? AnimalRejection(ZDO? animal)
    {
        if (animal == null) return "animal_missing";
        if (!animal.IsValid()) return "animal_invalid";
        if (!animal.Persistent) return "animal_not_persistent";
        if (!Adult(animal)) return "animal_prefab_changed";
        if (!animal.GetBool(ZDOVars.s_tamed)) return "animal_not_tamed";
        if (animal.GetBool(ZDOVars.s_dead)) return "animal_dead";
        if (animal.GetLong(ZDOVars.s_user) != 0) return "animal_ridden";
        if (!PlayerWorldScope.Finite(animal.GetPosition())) return "animal_position_invalid";
        return null;
    }
    internal static bool Eligible(ZDO? animal) =>
        AnimalRejection(animal) == null && NativeCharacterHealth.IsAlive(animal!);
    internal static bool Adult(ZDO animal) => AdultIds.Contains(animal.GetPrefab());
    internal static bool Fighter(ZDO animal) => Eligible(animal) && animal.GetPrefab() != "Boar".GetStableHashCode() &&
        animal.GetPrefab() != "Hen".GetStableHashCode();
    internal static float HostFollowStopMeters { get; set; }
    private static readonly int FriendlySkeleton = "Skeleton_Friendly".GetStableHashCode();
    internal static bool AllowNativeFollow(BaseAI ai, GameObject target, float stopMeters)
    {
        if (stopMeters <= 0 || target == null || ai is not MonsterAI monster || monster.GetFollowTarget() != target ||
            (target.transform.position - ai.transform.position).sqrMagnitude > stopMeters * stopMeters ||
            target.GetComponent<Player>() == null)
            return true;
        var animal = ai.GetComponent<ZNetView>()?.GetZDO();
        if (animal == null || !animal.IsOwner() || animal.GetLong(ZDOVars.s_user) != 0 ||
            !(animal.GetPrefab() == FriendlySkeleton || Adult(animal) && animal.GetBool(ZDOVars.s_tamed)))
            return true;
        ai.StopMoving();
        return false;
    }

    internal static void Send(long owner, ZDOID animal, ZDOID actor) => ZRoutedRpc.instance.InvokeRoutedRPC(owner, animal, "Command", actor, false);
    // Travel supplies its existing consent/stop machinery only while it is running.
    internal static TamePetCommands? PetCommands;
    internal static Func<Player?, ZNetPeer?, ZDO, bool>? TravelPet;
    internal static Func<ZDOID, bool>? TravelBusy;
    internal static Func<ZDOID, ZDOID, bool>? TravelFollower;
    private static readonly ConditionalWeakTable<ZDOMan, Dictionary<ZDOID, float>> Budgets = new();
    internal static bool TryStart(ZDOID actor, float now)
    {
        if (ZDOMan.instance == null) return false;
        var last = Budgets.GetOrCreateValue(ZDOMan.instance);
        if (last.TryGetValue(actor, out var previous) && now - previous < 1)
            return false;
        if (last.Count >= 128)
        {
            foreach (var id in new List<ZDOID>(last.Keys))
                if (now - last[id] >= 1)
                    last.Remove(id);
            if (last.Count >= 128)
                return false;
        }

        last[actor] = now;
        return true;
    }
}
