using System;
using System.Collections.Generic;
using System.Reflection.Emit;
using HarmonyLib;
using HeimKit.Core.Native;
using UnityEngine;

namespace HeimKit.Features.TameControls;
// Runs on the process currently simulating each animal.
internal sealed class TameControlsCombat : IDisposable
{
    internal const float CommandRange = 50f;
    private static readonly int Asksvin = "Asksvin".GetStableHashCode();
    internal sealed class Order
    {
        internal ZDOID Actor, Animal, Target;
        internal int Number;
        internal MonsterAI AI = null!;
        internal Player Player = null!;
        internal Character Enemy = null!;
        internal bool Selected, AssignedByUs, ReachedWeaponRange;
        internal string EndReason = "";
        internal float Deadline;
    }

    private static TameControlsCombat? _current;
    private readonly Action<Exception> _failed;
    private readonly Func<bool> _enabled;
    private readonly Func<Player, bool> _defenseAllowed;
    private readonly Action<Order, string> _trace;
    private readonly AccessTools.FieldRef<MonsterAI, Vector3> _lastPosition = NativeAccess.Field<MonsterAI, Vector3>("m_lastKnownTargetPos");
    private readonly AccessTools.FieldRef<MonsterAI, bool> _reachedPosition = NativeAccess.Field<MonsterAI, bool>("m_beenAtLastPos");
    private readonly AccessTools.FieldRef<MonsterAI, float> _sinceSensed = NativeAccess.Field<MonsterAI, float>("m_timeSinceSensedTargetCreature");
    private readonly Dictionary<MonsterAI, Order> _orders = new();
    private readonly List<Order> _ending = new();
    private readonly Dictionary<(ZDOID Actor, ZDOID Animal), (int Number, float Until)> _closed = new();
    private readonly List<(ZDOID Actor, ZDOID Animal)> _expired = new();
    private readonly Action<Order> _ended;
    private readonly Harmony _hooks = new("heimkit.tamecontrols.combat");
    private readonly Func<BaseAI, Vector3, bool> _path = NativeAccess.Method<Func<BaseAI, Vector3, bool>>(typeof(BaseAI), "HavePath", typeof(Vector3));
    private readonly AccessTools.FieldRef<MonsterAI, Character> _target = NativeAccess.Field<MonsterAI, Character>("m_targetCreature");
    private static readonly int Blockers = LayerMask.GetMask("piece", "Default", "static_solid", "Default_small", "terrain", "vehicle");
    internal TameControlsCombat(Action<Order> ended, Action<Exception> failed, Func<bool> enabled, Func<Player, bool> defenseAllowed, Action<Order, string> trace)
    {
        _ended = ended;
        _failed = failed;
        _enabled = enabled;
        _defenseAllowed = defenseAllowed;
        _trace = trace;
        try
        {
            _hooks.Patch(NativeAccess.Target(typeof(MonsterAI), "UpdateTarget", typeof(Humanoid), typeof(float), typeof(bool).MakeByRefType(), typeof(bool).MakeByRefType()),
                transpiler: new HarmonyMethod(typeof(TameControlsCombat), nameof(PatchFollowRange)));
            _hooks.Patch(NativeAccess.Target(typeof(BaseAI), "FindEnemy"), postfix: new HarmonyMethod(typeof(TameControlsCombat), nameof(PreferOrderedEnemy)));
        }
        catch
        {
            _hooks.UnpatchSelf();
            throw;
        }
        _current = this;
    }

    // UpdateTarget reads alertRange once for patrol, then once for a live follow target.
    // Replace only the second read. Sensing, patrol, alerting and weapon reach retain their native values.
    private static IEnumerable<CodeInstruction> PatchFollowRange(IEnumerable<CodeInstruction> instructions)
    {
        var range = AccessTools.Field(typeof(MonsterAI), nameof(MonsterAI.m_alertRange));
        int reads = 0;
        foreach (var instruction in instructions)
        {
            if (instruction.LoadsField(range) && ++reads == 2)
            {
                instruction.opcode = OpCodes.Call;
                instruction.operand = AccessTools.Method(typeof(TameControlsCombat), nameof(FollowRange));
            }
            yield return instruction;
        }
        if (reads != 2) throw new InvalidOperationException("Unexpected MonsterAI.UpdateTarget follow range checks.");
    }

    private static float FollowRange(MonsterAI ai)
    {
        var self = _current;
        if (self == null || !self._enabled()) return ai.m_alertRange;
        if (self._orders.TryGetValue(ai, out var order) && ai.GetTargetCreature() == order.Enemy &&
            ai.GetFollowTarget() == order.Player?.gameObject)
            return CommandRange;
        var animal = ai.GetComponent<ZNetView>()?.GetZDO();
        if (animal != null && animal.GetPrefab() == Asksvin && animal.IsOwner() && animal.GetBool(ZDOVars.s_tamed) &&
            animal.GetLong(ZDOVars.s_user) == 0 && ai.GetFollowTarget()?.GetComponent<Player>() is Player followed && self._defenseAllowed(followed))
            return CommandRange;
        return ai.m_alertRange;
    }

    internal static bool CanDesignate(Player player, Character enemy) => enemy != null && enemy.GetBaseAI() != null &&
        !enemy.IsDead() && !enemy.IsPlayer() && !enemy.IsTamed() && !enemy.m_aiSkipTarget && !enemy.GetBaseAI().IsSleeping() &&
        BaseAI.IsEnemy(player, enemy) && BaseAI.IsEnemy(enemy, player) &&
        Vector3.Distance(player.transform.position, enemy.transform.position) <= CommandRange &&
        !ParticleMist.IsMistBlocked(player.GetCenterPoint(), enemy.GetCenterPoint()) &&
        !Physics.Linecast(player.m_eye.position, enemy.GetCenterPoint(), Blockers, QueryTriggerInteraction.Ignore);
    internal bool Start(ZDOID actor, int number, ZDOID animal, ZDOID target)
    {
        if (_closed.TryGetValue((actor, animal), out var closed) && closed.Number >= number && Time.unscaledTime <= closed.Until)
            return false;
        var scene = ZNetScene.instance;
        var ai = scene?.FindInstance(animal)?.GetComponent<MonsterAI>();
        var player = scene?.FindInstance(actor)?.GetComponent<Player>();
        var enemy = scene?.FindInstance(target)?.GetComponent<Character>();
        if (ai != null && _orders.TryGetValue(ai, out var current))
            return current.Actor == actor && current.Number == number && current.Target == target;
        if (ai == null || player == null || enemy == null || _orders.Count >= 128 ||
            Vector3.Distance(player.transform.position, ai.transform.position) > 20 || !CanDesignate(player, enemy))
            return false;
        var order = new Order
        {
            Actor = actor,
            Animal = animal,
            Target = target,
            Number = number,
            AI = ai,
            Player = player,
            Enemy = enemy,
            Deadline = Time.unscaledTime + 8
        };
        var humanoid = ai.GetComponent<Humanoid>();
        if (humanoid == null ||
            !humanoid.GetInventory().GetAllItems().Exists(item => item.m_shared.m_aiTargetType == ItemDrop.ItemData.AiTarget.Enemy &&
            item.m_shared.m_attack != null && !string.IsNullOrEmpty(item.m_shared.m_attack.m_attackAnimation)))
            return false;
        if (!Valid(order) || !_path(ai, enemy.transform.position))
            return false;
        _orders.Add(ai, order);
        _trace(order, "approach_accepted");
        return true;
    }

    private static bool Valid(Order order)
    {
        var ai = order.AI;
        var enemy = order.Enemy;
        var player = order.Player;
        if (ai == null || player == null || player.IsDead() || player.IsTeleporting() || enemy == null || enemy.IsDead() ||
            enemy.IsTamed() || enemy.IsPlayer() || enemy.m_aiSkipTarget || enemy.GetBaseAI() == null ||
            enemy.GetBaseAI().IsSleeping() || ai.IsSleeping() || ai.GetFollowTarget() != player.gameObject ||
            TameOrders.TravelBusy?.Invoke(order.Animal) == true)
            return false;
        var z = ai.GetComponent<ZNetView>()?.GetZDO();
        return z!= null && z.IsOwner() && TameOrders.Fighter(z) && z.GetString(ZDOVars.s_follow) == player.GetPlayerName() &&
            !ai.GetComponent<Humanoid>().m_aiCannotTargetOthers && BaseAI.IsEnemy(player, enemy) && BaseAI.IsEnemy(enemy, player) &&
            ai.IsEnemy(enemy) &&
            Vector3.Distance(enemy.transform.position, player.transform.position) <= CommandRange &&
            (ai.CanSenseTarget(enemy) || CanDesignate(player, enemy));
    }

    private static void PreferOrderedEnemy(BaseAI __instance, ref Character __result)
    {
        var self = _current;
        if (self == null || self._orders.Count == 0 || __instance is not MonsterAI ai || !self._orders.TryGetValue(ai, out var order))
            return;
        try
        {
            if (order.Selected && ai.GetTargetCreature() != order.Enemy || !Valid(order))
            {
                self.End(order, "target_or_follower_ineligible");
                return;
            }

            if (!self._path(ai, order.Enemy.transform.position))
            {
                self.End(order, "path_unavailable");
                return;
            }
            if (!order.Selected)
            {
                order.AssignedByUs = __result != order.Enemy && ai.GetTargetCreature() != order.Enemy;
                self._sinceSensed(ai) = 0;
            }
            if (!ai.CanSenseTarget(order.Enemy))
            {
                // The player has sight of this enemy. Let native search movement approach its reported position.
                self._lastPosition(ai) = order.Enemy.transform.position;
                self._reachedPosition(ai) = false;
            }
            order.Selected = true;
            __result = order.Enemy;
        }
        catch (Exception error)
        {
            self._failed(error);
        }
    }

    internal bool Touch(ZDOID actor, int number, ZDOID animal, bool cancel)
    {
        if (cancel)
            Remember(actor, animal, number);
        foreach (var order in _orders.Values)
            if (order.Actor == actor && order.Number == number && order.Animal == animal)
            {
                if (cancel)
                    End(order, "recalled");
                else
                    order.Deadline = Time.unscaledTime + 8;
                return true;
            }

        return false;
    }

    internal void Tick(float now)
    {
        _expired.Clear();
        foreach (var pair in _closed)
            if (now > pair.Value.Until)
                _expired.Add(pair.Key);
        foreach (var key in _expired)
            _closed.Remove(key);
        _ending.Clear();
        foreach (var order in _orders.Values)
        {
            if (now >= order.Deadline) order.EndReason = "owner_timeout";
            else if (!Valid(order)) order.EndReason = "target_or_follower_ineligible";
            else if (order.Selected && order.AI.GetTargetCreature() != order.Enemy) order.EndReason = "native_target_lost";
            if (order.EndReason.Length != 0) _ending.Add(order);
            else if (order.Selected && !order.ReachedWeaponRange)
            {
                var weapon = order.AI.GetComponent<Humanoid>().GetCurrentWeapon();
                if (weapon != null && Vector3.Distance(order.AI.transform.position, order.Enemy.transform.position) -
                    order.Enemy.GetRadius() < weapon.m_shared.m_aiAttackRange)
                {
                    order.ReachedWeaponRange = true;
                    _trace(order, "within_weapon_range");
                }
            }
        }
        foreach (var order in _ending)
            End(order, order.EndReason);
    }

    private void Remember(ZDOID actor, ZDOID animal, int number)
    {
        var key = (actor, animal);
        if (_closed.TryGetValue(key, out var previous) && previous.Number > number)
            return;
        if (_closed.Count < 512 || _closed.ContainsKey(key))
            _closed[key] = (number, Time.unscaledTime + 10);
    }

    private void End(Order order, string reason)
    {
        Remember(order.Actor, order.Animal, order.Number);
        _orders.Remove(order.AI);
        if (order.AssignedByUs && order.AI != null && order.AI.GetComponent<ZNetView>()?.IsOwner() == true &&
            order.AI.GetTargetCreature() == order.Enemy)
            _target(order.AI) = null!;
        _trace(order, reason);
        _ended(order);
    }

    public void Dispose()
    {
        try
        {
            foreach (var order in new List<Order>(_orders.Values))
                End(order, "owner_shutdown");
        }
        finally
        {
            _hooks.UnpatchSelf();
            if (ReferenceEquals(_current, this))
                _current = null;
        }
    }
}
