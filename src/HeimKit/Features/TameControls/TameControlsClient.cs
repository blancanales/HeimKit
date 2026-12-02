using System;
using System.Collections.Generic;
using System.Linq;
using BepInEx.Logging;
using HarmonyLib;
using HeimKit.Client;
using HeimKit.Core.Diagnostics;
using HeimKit.Core.Native;
using UnityEngine;

namespace HeimKit.Features.TameControls;
internal sealed class TameControlsClient : IDisposable
{
    private readonly RaycastHit[] _aimHits = new RaycastHit[64];
    private static readonly Lazy<Func<Player, bool>> TakesInput = new(() => NativeAccess.Method<Func<Player, bool>>(typeof(Player), "TakeInput"));
    private static readonly Lazy<AccessTools.FieldRef<Player, int>> AimMask = new(() => NativeAccess.Field<Player, int>("m_interactMask"));
    private static TameControlsClient? _current;
    private readonly ClientSettings _settings;
    private readonly ClientLink _link;
    private readonly ManualLogSource _log;
    private readonly ClientTraceWriter _writer;
    private readonly DiagnosticBudget _budget = new();
    private readonly Collider[] _hits = new Collider[64];
    private readonly HashSet<ZDOID> _defensePlayers = new();
    private bool _requestedSnapshot, _advertisedAttack;
    internal static bool LocalDefense(Player player) => player == Player.m_localPlayer && _current is { _failed: false } client && client._settings.Attack.Value;
    private bool DefenseAllowed(Player player) => (player != Player.m_localPlayer || _settings.Attack.Value) &&
        (Standalone ? LocalDefense(player) : _defensePlayers.Contains(player.GetZDOID()));
    private readonly HashSet<ZDOID> _ownedGroup = new();
    private readonly Harmony _hooks = new("heimkit.tamecontrols.pet");
    private readonly Harmony _spacingHooks = new("heimkit.tametravel.ownerfollow");
    private float _hostStopMeters, _stopMeters;
    private TameControlsCombat? _combat;
    private ZRpc? _rpc;
    private ZDOMan? _world;
    private ZDOID _character;
    private int _sequence, _active, _policy;
    private float _hello, _policyUntil, _next, _pendingUntil;
    private bool _identified, _installed, _failed, _cancelSent;
    private bool Local => ZNet.instance != null && ZNet.instance.IsServer();
    private bool Standalone => !Local && !_identified && _link.State == LinkState.ClientOnly;
    private bool _audited;
    private int Policy
    {
        get
        {
            if (Local) return TameControlsController.Current?.Policy ?? 0;
            if (_link.State is LinkState.ServerDisabled or LinkState.VersionMismatch) return 0;
            if (Standalone) return _audited ? 3 : 0;
            return Time.unscaledTime < _policyUntil ? _policy : 0;
        }
    }

    internal TameControlsClient(ClientSettings settings, ClientLink link, ManualLogSource log)
    {
        _settings = settings;
        _link = link;
        _log = log;
        _writer = new(log, "HeimKit-tamecontrols.log");
        _current = this;
    }

    internal void Tick(float now)
    {
        if (_failed)
            return;
        try
        {
            Update(now);
        }
        catch (Exception error)
        {
            Fail(error);
        }
    }

    private void Update(float now)
    {
        var player = Player.m_localPlayer;
        var net = ZNet.instance;
        var rpc = net != null && !net.IsServer() ? net.GetServerPeer()?.m_rpc : null;
        var character = player?.GetZDOID() ?? ZDOID.None;
        if (!ReferenceEquals(_world, ZDOMan.instance) || !ReferenceEquals(_rpc, rpc) || character != _character)
        {
            bool knownHost = ReferenceEquals(_rpc, rpc) && _identified;
            Reset();
            _identified = knownHost;
            _world = ZDOMan.instance;
            _audited = _world != null && global::Version.CurrentVersion.ToString() == HeimKit.Configuration.GameVersionCompatibility.AuditedVersion;
            _rpc = rpc;
            _character = character;
            _rpc?.Register<ZPackage>(TameControlsWire.ToClient, Receive);
            _rpc?.Register<ZPackage>(HeimKit.Core.Control.ControlProtocol.GameplayHost, HostPresent);
        }

        if (player == null || _world == null || character.IsNone() || net == null || ZNetScene.instance == null)
            return;
        if (!Local && _rpc?.IsConnected() == true && (now >= _hello || _identified && _advertisedAttack != _settings.Attack.Value))
        {
            _hello = now + (Standalone ? 45 : 3);
            if (!_identified)
                _rpc.Invoke(HeimKit.Core.Control.ControlProtocol.GameplayProbe, new ZPackage());
            if (_identified || _link.State == LinkState.Connected)
            {
                _advertisedAttack = _settings.Attack.Value;
                Send(new(TameMessage.Hello, number: _requestedSnapshot ? 0 : 1, actor: character, value: _advertisedAttack ? 1 : 0));
            }
        }

        int policy = Policy;
        float stopMeters = Local ? 0 : Standalone && _audited ? 6 :
            _identified && Time.unscaledTime < _policyUntil && _link.State != LinkState.ServerDisabled &&
            _link.State != LinkState.VersionMismatch ? _hostStopMeters : 0;
        if (_stopMeters == 0 && stopMeters > 0)
            _spacingHooks.Patch(NativeAccess.Target(typeof(BaseAI), "Follow", typeof(GameObject), typeof(float)),
                prefix: new HarmonyMethod(typeof(TameControlsClient), nameof(OwnerFollow)));
        if (_stopMeters > 0 && stopMeters == 0)
            _spacingHooks.UnpatchSelf();
        _stopMeters = stopMeters;
        if ((policy & 1) != 0 && _settings.Pet.Value && !_installed)
        {
            _hooks.Patch(NativeAccess.Target(typeof(Tameable), "Interact", typeof(Humanoid), typeof(bool), typeof(bool)), prefix: new HarmonyMethod(typeof(TameControlsClient), nameof(BeforePet)), postfix: new HarmonyMethod(typeof(TameControlsClient), nameof(AfterPet)));
            _installed = true;
        }

        if (_installed && ((policy & 1) == 0 || !_settings.Pet.Value))
        {
            _hooks.UnpatchSelf();
            _installed = false;
        }

        if (!Local && (policy & 2) != 0)
            _combat ??= new(Ended, Fail, () => (Policy & 2) != 0, DefenseAllowed, TraceCombat);
        else if (_combat != null)
        {
            _combat.Dispose();
            _combat = null;
        }

        if (_active != 0 && ((policy & 2) == 0 || !_settings.Attack.Value || player.IsDead() || player.IsTeleporting()))
            Cancel();
        if (now >= _next)
        {
            _next = now + .5f;
            foreach (var id in _ownedGroup)
                _combat?.Touch(character, _active, id, false);
            _combat?.Tick(now);
            if (_active != 0 && _pendingUntil > 0 && now >= _pendingUntil)
            {
                Cancel();
                _active = 0;
                _pendingUntil = 0;
                Notice("Attack order unconfirmed.");
            }
        }

        var key = _settings.AttackKey.Value;
        if ((policy & 2) == 0 || !_settings.Attack.Value || key == KeyCode.None || !ZInput.GetKeyDown(key, false) ||
            ControlPanel.GameplayBlocked || player.IsDead() || Hud.instance == null || !TakesInput.Value(player) ||
            player.InPlaceMode() || player.IsTeleporting() || KeyConflict(key, _settings.MenuKey.Value) != null)
            return;
        if (_active != 0)
        {
            Cancel();
            return;
        }

        var enemy = AimedCreature(player);
        if (enemy == null || !TameControlsCombat.CanDesignate(player, enemy))
        {
            Notice("Aim at a visible hostile creature.");
            return;
        }

        Trace("attack", _sequence + 1, enemy.GetZDOID());
        _active = ++_sequence;
        _cancelSent = false;
        if (Standalone)
            StartOwned(player, enemy);
        else
        {
            _pendingUntil = now + 8;
            Send(new(TameMessage.Attack, _active, _character, target: enemy.GetZDOID(), expires: ZNet.instance.GetTimeSeconds() + 5));
        }
    }

    private Character? AimedCreature(Player player)
    {
        var camera = GameCamera.instance;
        if (camera == null) return null;
        var origin = camera.transform.position;
        float length = TameControlsCombat.CommandRange + Vector3.Distance(origin, player.transform.position);
        int count = Physics.RaycastNonAlloc(origin, camera.transform.forward, _aimHits, length, AimMask.Value(player));
        if (count == _aimHits.Length) return null;
        Character? first = null;
        float nearest = float.PositiveInfinity;
        for (int i = 0; i < count; i++)
        {
            var hit = _aimHits[i];
            var body = hit.collider.attachedRigidbody;
            if (hit.distance >= nearest || body != null && body.gameObject == player.gameObject) continue;
            nearest = hit.distance;
            first = body != null ? body.GetComponent<Character>() : hit.collider.GetComponent<Character>();
        }
        return first;
    }

    private static bool OwnerFollow(BaseAI __instance, GameObject go) =>
        TameOrders.AllowNativeFollow(__instance, go, _current?._stopMeters ?? 0);

    private static void BeforePet(float ___m_lastPetTime, out float __state) => __state = ___m_lastPetTime;
    private static void AfterPet(Tameable __instance, Humanoid user, bool hold, bool alt, bool __result, float __state, float ___m_lastPetTime)
    {
        var self = _current;
        if (self == null || !__result || hold || alt || __state == ___m_lastPetTime || __instance.m_commandable ||
            user != Player.m_localPlayer || (self.Policy & 1) == 0 || !self._settings.Pet.Value)
            return;
        try
        {
            var z = __instance.GetComponent<ZNetView>()?.GetZDO();
            if (!TameOrders.Eligible(z) || z!.GetPrefab() == TameOrders.Wolf)
                return;
            self.Trace("pet", self._sequence + 1, z.m_uid);
            if (!self.Standalone)
            {
                self.Send(new(TameMessage.Pet, ++self._sequence, actor: user.GetZDOID(), animal: z.m_uid, expires: ZNet.instance.GetTimeSeconds() + 5));
                return;
            }

            var player = Player.m_localPlayer;
            if (!z.IsOwner() || player.IsDead() || !UniqueLocalName(player) || !TameOrders.TryStart(player.GetZDOID(), Time.unscaledTime))
                return;
            var ai = __instance.GetComponent<MonsterAI>();
            if (ai == null)
                return;
            var current = ai.GetFollowTarget();
            string saved = z.GetString(ZDOVars.s_follow);
            if (!(current == null && saved.Length == 0 || current == player.gameObject && saved == player.GetPlayerName()))
                return;
            __instance.Command(player, true);
        }
        catch (Exception error)
        {
            self.Fail(error);
        }
    }

    private static bool UniqueLocalName(Player player) => ZNet.instance.GetPlayerList().Count(p => p.m_name == player.GetPlayerName()) == 1;
    private void StartOwned(Player player, Character enemy)
    {
        if (_combat == null || !UniqueLocalName(player) || !TameOrders.TryStart(_character, Time.unscaledTime))
        {
            _active = 0;
            return;
        }

        int count = Physics.OverlapSphereNonAlloc(player.transform.position, 20, _hits, LayerMask.GetMask("character", "character_net"));
        var candidates = new Dictionary<ZDOID, float>();
        for (int i = 0; i < count; i++)
        {
            var ai = _hits[i].GetComponentInParent<MonsterAI>();
            var z = ai?.GetComponent<ZNetView>()?.GetZDO();
            if (z!= null && z.IsOwner() && TameOrders.Fighter(z) && ai!.GetFollowTarget() == player.gameObject)
                candidates[z.m_uid] = (ai.transform.position - player.transform.position).sqrMagnitude;
        }

        foreach (var pair in candidates.OrderBy(p => p.Value).ThenBy(p => p.Key, Comparer<ZDOID>.Create(NativeIdentity.Compare)))
        {
            if (_combat.Start(_character, _active, pair.Key, enemy.GetZDOID()))
                _ownedGroup.Add(pair.Key);
            if (_ownedGroup.Count == 8)
                break;
        }

        if (_ownedGroup.Count == 0)
        {
            _active = 0;
            Notice("No eligible followers accepted the order.");
        }
        else
            Notice($"{_ownedGroup.Count} follower(s) accepted the attack order.");
    }

    private void Cancel()
    {
        if (_cancelSent || _active == 0)
            return;
        Trace("cancel", _active, ZDOID.None);
        _cancelSent = true;
        if (Standalone)
        {
            foreach (var animal in _ownedGroup.ToArray())
                _combat?.Touch(_character, _active, animal, true);
            _active = 0;
            Notice("Attack order cancelled.");
        }
        else
        {
            _pendingUntil = Time.unscaledTime + 8;
            Send(new(TameMessage.Cancel, _active, _character));
        }
    }

    private void Ended(TameControlsCombat.Order order)
    {
        if (_ownedGroup.Remove(order.Animal))
        {
            if (_ownedGroup.Count == 0)
                _active = 0;
            return;
        }

        Send(new(TameMessage.Ended, order.Number, order.Actor, order.Animal));
    }

    private void HostPresent(ZRpc rpc, ZPackage payload)
    {
        if (!ReferenceEquals(rpc, _rpc) || payload.Size() != 0)
            return;
        if (!_identified && _ownedGroup.Count != 0)
            Cancel();
        _identified = true;
    }

    private void Receive(ZRpc rpc, ZPackage payload)
    {
        if (_failed || !ReferenceEquals(rpc, _rpc) || Local || !TameControlsWire.Read(payload, out var m))
            return;
        try
        {
            Handle(m);
        }
        catch (Exception error)
        {
            Fail(error);
        }
    }

    internal static void LocalReply(TameControlsWire m) => _current?.Handle(m);
    private void Handle(TameControlsWire m)
    {
        if (m.Kind == TameMessage.Policy)
        {
            if (!_identified && _ownedGroup.Count != 0)
                Cancel();
            _identified = true;
            _hostStopMeters = m.Number is >= 300 and <= 1200 ? m.Number / 100f : 0;
            _policy = m.Value & 3;
            _policyUntil = Time.unscaledTime + 8;
            return;
        }

        if (m.Kind == TameMessage.DefensePreference && _identified && m.Actor.IsNone())
        {
            _defensePlayers.Clear();
            _requestedSnapshot = true;
            return;
        }

        if (m.Kind == TameMessage.DefensePreference && _identified && !m.Actor.IsNone())
        {
            if (m.Value == 1) _defensePlayers.Add(m.Actor);
            else _defensePlayers.Remove(m.Actor);
            return;
        }

        if (m.Kind == TameMessage.PetConfirmed && m.Actor == _character)
        {
            var tame = ZNetScene.instance?.FindInstance(m.Animal)?.GetComponent<Tameable>();
            string name = tame != null ? tame.GetHoverName() : "Animal";
            Player.m_localPlayer?.Message(MessageHud.MessageType.Center, name + (m.Value == 1 ? " $hud_tamefollow" : " $hud_tamestay"));
            return;
        }

        if (m.Kind == TameMessage.Result && m.Number == _active)
        {
            if (m.Value == 2 && _cancelSent)
                return;
            _pendingUntil = 0;
            if (m.Value == 2)
                return;
            Notice(m.Value == 3 ? "Order withdrawn. Owner confirmation timed out." : _cancelSent ? "Attack order cancelled." : m.Value == 1 ? "Attack order ended." : "No eligible followers accepted the order.");
            _active = 0;
            return;
        }

        if (m.Kind == TameMessage.Assign)
        {
            bool accepted = m.Expires >= ZNet.instance.GetTimeSeconds() && (Policy & 2) != 0 &&
                _combat?.Start(m.Actor, m.Number, m.Animal, m.Target) == true;
            Trace(accepted ? "owner_accepted" : "owner_skipped", m.Number, m.Animal);
            Send(new(accepted ? TameMessage.Accepted : TameMessage.Ended, m.Number, m.Actor, m.Animal));
        }

        if (m.Kind == TameMessage.Renew && m.Expires >= ZNet.instance.GetTimeSeconds() || m.Kind == TameMessage.Recall)
        {
            bool present = _combat?.Touch(m.Actor, m.Number, m.Animal, m.Kind == TameMessage.Recall) == true;
            if (m.Kind == TameMessage.Renew || !present)
                Send(new(present ? TameMessage.Accepted : TameMessage.Ended, m.Number, m.Actor, m.Animal));
        }
    }

    private void Send(TameControlsWire m)
    {
        if (Local)
            TameControlsController.Current?.Local(m);
        else if (_rpc?.IsConnected() == true)
            _rpc.Invoke(TameControlsWire.ToHost, m.Pack());
    }

    internal static readonly KeyCode[] ShortcutKeys = ((KeyCode[])Enum.GetValues(typeof(KeyCode))).Where(k => (int)k >= (int)KeyCode.A &&
        (int)k <= (int)KeyCode.Z || (int)k >= (int)KeyCode.F1 && (int)k <= (int)KeyCode.F12 || (int)k >= (int)KeyCode.Alpha0 &&
        (int)k <= (int)KeyCode.Alpha9).ToArray();
    internal static string? KeyConflict(KeyCode key, KeyCode menu)
    {
        if (key == KeyCode.None)
            return null;
        if (key == menu)
            return "HeimKit Settings";
        if (ZInput.instance == null)
            return null;
        var buttons = NativeAccess.Field<ZInput, Dictionary<string, ZInput.ButtonDef>>("m_buttons")(ZInput.instance);
        if (Array.IndexOf(ShortcutKeys, key) < 0)
            return "unsupported keyboard key";
        string native = key.ToString();
        string path = "<Keyboard>/" + (native.StartsWith("Alpha", StringComparison.Ordinal) ? native.Substring(5) : native);
        foreach (var b in buttons.Values)
            if ((b.Rebindable || b.Name.StartsWith("Hotbar", StringComparison.Ordinal)) &&
                b.ButtonAction != null && b.ButtonAction.bindings.Count > 0 &&
                string.Equals(b.GetActionPath(), path, StringComparison.OrdinalIgnoreCase))
                return b.Name;
        return null;
    }

    private static void Notice(string text) => Player.m_localPlayer?.Message(MessageHud.MessageType.TopLeft, text);
    private void Trace(string action, int request, ZDOID animal)
    {
        if (_settings.TraceControls.Value && _budget.Reserve(Time.unscaledTime, "orders", 60))
            _writer.Write($"[TameControls.client] {action} request={request} actor={_character} animal={animal}");
    }

    private void TraceCombat(TameControlsCombat.Order order, string stage)
    {
        if (_settings.TraceControls.Value && _budget.Reserve(Time.unscaledTime, "combat", 60))
            _writer.Write($"[TameControls.client] {stage} request={order.Number} actor={order.Actor} animal={order.Animal} target={order.Target}");
    }

    private void Fail(Exception error)
    {
        _failed = true;
        DiagnosticLog.Write(_log, "TameControls", CoreLogTopics.Lifecycle, "Client controls disabled after failure.", level: LogLevel.Error, error: error);
        Reset();
    }

    private void Reset()
    {
        if (_active != 0)
            Cancel();
        _combat?.Dispose();
        _combat = null;
        _ownedGroup.Clear();
        _defensePlayers.Clear();
        _requestedSnapshot = false;
        if (_installed)
            _hooks.UnpatchSelf();
        _installed = false;
        _spacingHooks.UnpatchSelf();
        _stopMeters = _hostStopMeters = 0;
        _rpc?.Unregister(TameControlsWire.ToClient);
        _rpc?.Unregister(HeimKit.Core.Control.ControlProtocol.GameplayHost);
        _active = 0;
        _identified = false;
        _policy = 0;
        _pendingUntil = _policyUntil = _hello = 0;
        _rpc = null;
    }

    public void Dispose()
    {
        Reset();
        _writer.Dispose();
        if (ReferenceEquals(_current, this))
            _current = null;
    }
}
