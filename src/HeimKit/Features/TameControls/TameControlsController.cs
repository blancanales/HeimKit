using System;
using System.Collections.Generic;
using System.Linq;
using BepInEx.Logging;
using HeimKit.Core.Diagnostics;
using HeimKit.Core.Native;
using HeimKit.Core.Players;
using HeimKit.Core.Prefabs;
using HeimKit.Core.World;
using UnityEngine;

namespace HeimKit.Features.TameControls;
internal sealed class TameControlsController : IDisposable
{
    private sealed class Participant
    {
        internal ZDO Animal = null!;
        internal long Owner;
        internal bool Accepted;
        internal float LastAck;
    }

    private sealed class Group
    {
        internal ZDOID Actor, Target;
        internal int Number;
        internal float Started, Renew;
        internal ZNetPeer? Peer;
        internal bool Reported, Cancelling, Truncated;
        internal int Eligible;
        internal float CancelDeadline;
        internal readonly List<Participant> Animals = new();
    }

    private sealed class Connection
    {
        internal ZNetPeer Peer = null!;
        internal bool Capable;
        internal int Latest;
        internal float NextHello, PreferenceUntil;
        internal ZDOID DefenseActor;
    }

    internal static TameControlsController? Current { get; private set; }

    private readonly TameControlsSettings _settings;
    private readonly ManualLogSource _log;
    private readonly PlayerServices _players;
    private readonly TameControls _module;
    private readonly HashSet<ZDOID> _defensePlayers = new();
    private readonly HashSet<ZDOID> _nextDefensePlayers = new();
    private readonly Dictionary<ZRpc, Connection> _clients = new();
    private readonly Dictionary<ZDOID, Group> _groups = new();
    private readonly TamePetCommands _pets;
    private readonly CandidateSubscription _nearby;
    private readonly TameControlsCombat _combat;
    private float _next;
    private int _localSequence;
    internal int Policy => (_settings.Pet.Value ? 1 : 0) | (_settings.Attack.Value ? 2 : 0);

    internal TameControlsController(TameControls module, TameControlsSettings settings, ManualLogSource log, PlayerServices players)
    {
        _module = module;
        _settings = settings;
        _log = log;
        _players = players;
        _nearby = WorldObjectProvider.Current.Subscribe("TameControls", TameOrders.Adult, ScanKind.Nearby);
        _combat = new(order => OwnerResult(order.Actor, order.Number, order.Animal, ZDOMan.GetSessionID(), false), module.Fail, () => _settings.Attack.Value, player => _defensePlayers.Contains(player.GetZDOID()), TraceCombat);
        _pets = new TamePetCommands(Actor, Feedback, (peer, actor, animal, following) =>
            Reply(peer, new(TameMessage.PetConfirmed, actor: actor, animal: animal, value: following ? 1 : 0)));
        Current = this;
    }

    private readonly DiagnosticBudget _combatBudget = new();
    private void TraceCombat(TameControlsCombat.Order order, string stage)
    {
        if (_settings.DebugLogging.Enabled && _combatBudget.Reserve(Time.unscaledTime, "combat", 60))
            DiagnosticLog.WriteObservation(_log, "TameControls", _settings.DebugLogging, new LogTopic("owner_combat"),
                $"stage={stage} request={order.Number} actor={order.Actor} animal={order.Animal} target={order.Target}");
    }

    internal void Tick(float now)
    {
        if (now < _next)
            return;
        _next = now + .5f;
        foreach (var peer in _players.Presence.Peers)
        {
            if (!_settings.ClientSupport.Value || !peer.IsReady() || _clients.ContainsKey(peer.m_rpc))
                continue;
            _clients.Add(peer.m_rpc, new Connection { Peer = peer });
            peer.m_rpc.Register<ZPackage>(TameControlsWire.ToHost, Receive);
        }

        foreach (var rpc in _clients.Keys.Where(r => PlayerPeerLookup.Ready(_players.Presence.Peers, r) == null).ToArray())
        {
            rpc.Unregister(TameControlsWire.ToHost);
            _clients.Remove(rpc);
        }

        RefreshDefensePlayers(now);
        _combat.Tick(now);
        _pets.Tick(now);
        foreach (var group in _groups.Values.ToArray())
        {
            if (group.Cancelling)
            {
                if (group.Animals.Count == 0 || now >= group.CancelDeadline)
                    Finish(group);
                continue;
            }

            if (!_settings.Attack.Value || Actor(group.Peer)?.m_uid != group.Actor || !NativeCharacterHealthAlive(group.Target))
            {
                Finish(group);
                continue;
            }

            foreach (var p in group.Animals.ToArray())
                if (!TameOrders.Fighter(p.Animal) || p.Animal.GetOwner() != p.Owner ||
                    TameOrders.TravelBusy?.Invoke(p.Animal.m_uid) == true || (!p.Accepted && now - group.Started > 4) ||
                    (p.Accepted && now - p.LastAck > 8) || !OwnerAvailable(p.Owner))
                    Remove(group, p);
            if (group.Animals.Count == 0)
            {
                Finish(group);
                continue;
            }

            if (!group.Reported && group.Animals.All(p => p.Accepted))
            {
                Feedback(group.Peer, group.Actor, $"{group.Animals.Count} of {group.Eligible} nearby follower(s) accepted the attack order." +
                    (group.Truncated ? " Area search limit reached." : ""));
                group.Reported = true;
                Reply(group.Peer, new(TameMessage.Result, group.Number, group.Actor, value: 2));
            }

            if (now < group.Renew)
                continue;
            group.Renew = now + 2;
            foreach (var p in group.Animals.ToArray())
                SendOwner(group, p, TameMessage.Renew);
        }
    }

    private void RefreshDefensePlayers(float now)
    {
        _nextDefensePlayers.Clear();
        if (_settings.Attack.Value)
        {
            var local = Player.m_localPlayer;
            if (local != null && !local.IsDead() && TameControlsClient.LocalDefense(local))
                _nextDefensePlayers.Add(local.GetZDOID());
            if (_settings.ClientSupport.Value)
                foreach (var c in _clients.Values)
                    if (now < c.PreferenceUntil && !c.DefenseActor.IsNone() && c.DefenseActor == c.Peer.m_characterID)
                        _nextDefensePlayers.Add(c.DefenseActor);
        }
        foreach (var actor in _defensePlayers)
            if (!_nextDefensePlayers.Contains(actor)) BroadcastDefense(actor, false);
        foreach (var actor in _nextDefensePlayers)
            if (!_defensePlayers.Contains(actor)) BroadcastDefense(actor, true);
        _defensePlayers.Clear();
        _defensePlayers.UnionWith(_nextDefensePlayers);
    }

    private void BroadcastDefense(ZDOID actor, bool enabled)
    {
        foreach (var c in _clients.Values)
            if (c.Capable) Reply(c.Peer, new(TameMessage.DefensePreference, actor: actor, value: enabled ? 1 : 0));
    }

    private static bool NativeCharacterHealthAlive(ZDOID id) => ZDOMan.instance.GetZDO(id)is ZDO z && z.IsValid() && NativeCharacterHealth.IsAlive(z);
    private ZDO? Actor(ZNetPeer? peer)
    {
        if (peer != null)
            return TameCommandIdentity.Remote(_players.Presence, peer, out var z, true) == null ? z : null;
        var player = Player.m_localPlayer;
        if (player == null || !WorldActors.TryLocal(out var identity))
            return null;
        var record = WorldActors.Resolve(identity);
        return TameCommandIdentity.Local(_players.Presence, player, record, true) == null ? record : null;
    }

    private void Receive(ZRpc rpc, ZPackage payload)
    {
        if (!_clients.TryGetValue(rpc, out var c) || !TameControlsWire.Read(payload, out var m))
            return;
        try
        {
            if (PlayerPeerLookup.Ready(_players.Presence.Peers, rpc) != c.Peer)
                return;
            if (m.Kind == TameMessage.Hello)
            {
                if (Time.unscaledTime < c.NextHello)
                    return;
                c.NextHello = Time.unscaledTime + 1;
                bool snapshot = !c.Capable || m.Number == 1;
                c.Capable = true;
                var actor = Actor(c.Peer);
                c.DefenseActor = _settings.ClientSupport.Value && m.Value == 1 && actor != null && actor.m_uid == m.Actor ? m.Actor : ZDOID.None;
                c.PreferenceUntil = Time.unscaledTime + 8;
                Reply(c.Peer, new(TameMessage.Policy, number: (int)Math.Round(TameOrders.HostFollowStopMeters * 100), value: Policy));
                if (snapshot)
                {
                    Reply(c.Peer, new(TameMessage.DefensePreference));
                    foreach (var id in _defensePlayers) Reply(c.Peer, new(TameMessage.DefensePreference, actor: id, value: 1));
                }
                return;
            }

            if (!c.Capable || !_settings.ClientSupport.Value)
                return;
            if (m.Kind == TameMessage.Accepted || m.Kind == TameMessage.Ended)
            {
                OwnerResult(m.Actor, m.Number, m.Animal, c.Peer.m_uid, m.Kind == TameMessage.Accepted);
                return;
            }

            Request(c.Peer, m, ref c.Latest);
        }
        catch (Exception error)
        {
            _module.Fail(error);
        }
    }

    internal void Local(TameControlsWire m) => Request(null, m, ref _localSequence);
    private void Request(ZNetPeer? peer, TameControlsWire m, ref int latest)
    {
        var actor = Actor(peer);
        if (actor == null)
            return;
        if (m.Kind == TameMessage.Cancel)
        {
            if (m.Actor != actor.m_uid || m.Number <= 0)
                return;
            latest = Math.Max(latest, m.Number);
            if (_groups.TryGetValue(actor.m_uid, out var group) && group.Number == m.Number && !group.Cancelling)
            {
                group.Cancelling = true;
                group.CancelDeadline = Time.unscaledTime + 5;
                foreach (var animal in group.Animals.ToArray())
                    SendOwner(group, animal, TameMessage.Recall);
                if (group.Animals.Count == 0)
                    Finish(group);
            }

            return;
        }

        if (!m.CanStart(actor.m_uid, latest, ZNet.instance.GetTimeSeconds()))
            return;
        latest = m.Number;
        if (!TameOrders.TryStart(actor.m_uid, Time.unscaledTime))
        {
            if (m.Kind == TameMessage.Attack)
                Reply(peer, new(TameMessage.Result, m.Number));
            return;
        }

        if (m.Kind == TameMessage.Pet && _settings.Pet.Value)
            Pet(peer, actor, m.Animal);
        if (m.Kind == TameMessage.Attack)
            Start(peer, actor, m);
    }

    private void Pet(ZNetPeer? peer, ZDO actor, ZDOID id)
    {
        var z = ZDOMan.instance.GetZDO(id);
        if (!TameOrders.Eligible(z) || z!.GetPrefab() == TameOrders.Wolf || z.GetOwner() == 0 || !PetReach(actor, z) ||
            TameOrders.TravelBusy?.Invoke(id) == true)
            return;
        var definition = PrefabRegistry.Current.Prefab(z.GetPrefab());
        var tame = PrefabRegistry.Component<Tameable>(definition);
        if (tame == null || tame.m_commandable || PrefabRegistry.Component<MonsterAI>(definition) == null)
            return;
        if (_settings.DebugLogging.ConfiguredEnabled)
            DiagnosticLog.WriteObservation(_log, "TameControls", _settings.DebugLogging, new LogTopic("pet"), $"actor={actor.m_uid} animal={id} owner={z.GetOwner()} following={z.GetString(ZDOVars.s_follow)}");
        _pets.Toggle(peer, actor, z);
    }

    private static bool PetReach(ZDO actor, ZDO animal)
    {
        var player = ZNetScene.instance.FindInstance(actor)?.GetComponent<Player>();
        var body = ZNetScene.instance.FindInstance(animal)?.GetComponent<Character>();
        if (Character.InInterior(actor.GetPosition()) != Character.InInterior(animal.GetPosition()))
            return false;
        if (player == null || body == null)
            return Vector3.Distance(actor.GetPosition(), animal.GetPosition()) <= 5;
        var collider = body.GetComponent<CapsuleCollider>();
        return collider != null &&
            Vector3.Distance(player.m_eye.position, collider.ClosestPoint(player.m_eye.position)) <= player.m_maxInteractDistance + body.GetHoverOffset() + .5f;
    }

    private void Start(ZNetPeer? peer, ZDO actor, TameControlsWire m)
    {
        var group = new Group
        {
            Actor = actor.m_uid,
            Target = m.Target,
            Number = m.Number,
            Peer = peer,
            Started = Time.unscaledTime
        };
        if (!_settings.Attack.Value || _groups.ContainsKey(group.Actor) || !NativeCharacterHealthAlive(group.Target) ||
            Vector3.Distance(actor.GetPosition(), ZDOMan.instance.GetZDO(group.Target).GetPosition()) > TameControlsCombat.CommandRange)
        {
            Reply(peer, new(TameMessage.Result, m.Number));
            return;
        }

        long started = System.Diagnostics.Stopwatch.GetTimestamp();
        var loadedActor = ZNetScene.instance.FindInstance(actor)?.GetComponent<Player>();
        var loadedTarget = ZNetScene.instance.FindInstance(m.Target)?.GetComponent<Character>();
        if (loadedActor != null && loadedTarget != null && !TameControlsCombat.CanDesignate(loadedActor, loadedTarget))
        {
            Reply(peer, new(TameMessage.Result, m.Number));
            return;
        }

        var nearby = _nearby.Nearby(actor.GetPosition());
        group.Truncated = nearby != null && nearby.Count > 64;
        string name = actor.GetString(ZDOVars.s_playerName);
        int room = Math.Min(8, 128 - _groups.Values.Sum(g => g.Animals.Count));
        if (nearby != null && room > 0)
        {
            bool IsFollower(ZDO z)
            {
                if (!TameOrders.Fighter(z) || z.GetString(ZDOVars.s_follow) != name ||
                    Vector3.Distance(actor.GetPosition(), z.GetPosition()) > 20 ||
                    TameOrders.TravelBusy?.Invoke(z.m_uid) == true)
                    return false;
                return z.GetPrefab() == TameOrders.Wolf || _pets.Following(z.m_uid, actor.m_uid) ||
                    TameOrders.TravelFollower?.Invoke(z.m_uid, actor.m_uid) == true;
            }

            var fighters = nearby.Take(64).Where(IsFollower).OrderBy(z => (actor.GetPosition() - z.GetPosition()).sqrMagnitude).ThenBy(z => z.m_uid, Comparer<ZDOID>.Create(NativeIdentity.Compare));
            foreach (var z in fighters)
            {
                group.Eligible++;
                if (group.Animals.Count < room && OwnerAvailable(z.GetOwner()))
                    group.Animals.Add(new Participant { Animal = z, Owner = z.GetOwner() });
            }
        }

        if (_settings.DebugLogging.ConfiguredEnabled)
            DiagnosticLog.WriteObservation(_log, "TameControls", _settings.DebugLogging, new LogTopic("selection"), $"request={m.Number} actor={actor.m_uid} target={m.Target} inspected={Math.Min(64, nearby?.Count ?? 0)} truncated={nearby?.Count > 64} recipients={group.Animals.Count} elapsed_ms={(System.Diagnostics.Stopwatch.GetTimestamp() - started) * 1000d / System.Diagnostics.Stopwatch.Frequency:F2}");
        _groups.Add(group.Actor, group);
        foreach (var p in group.Animals.ToArray())
            SendOwner(group, p, TameMessage.Assign);
        if (group.Animals.Count == 0)
            Finish(group);
    }

    private Connection? Owner(long owner) => _clients.Values.FirstOrDefault(c => c.Capable && c.Peer.m_uid == owner && c.Peer.m_rpc.IsConnected());
    private bool OwnerAvailable(long owner) => owner == ZDOMan.GetSessionID() || Owner(owner) != null;
    private void SendOwner(Group g, Participant p, TameMessage kind)
    {
        if (p.Owner == ZDOMan.GetSessionID())
        {
            if (kind == TameMessage.Assign)
                OwnerResult(g.Actor, g.Number, p.Animal.m_uid, p.Owner, _combat.Start(g.Actor, g.Number, p.Animal.m_uid, g.Target));
            else
            {
                bool present = _combat.Touch(g.Actor, g.Number, p.Animal.m_uid, kind == TameMessage.Recall);
                OwnerResult(g.Actor, g.Number, p.Animal.m_uid, p.Owner, present && kind == TameMessage.Renew);
            }
        }
        else if (Owner(p.Owner)is Connection c)
            Reply(c.Peer, new(kind, g.Number, g.Actor, p.Animal.m_uid, g.Target, expires: ZNet.instance.GetTimeSeconds() + 5));
    }

    private void OwnerResult(ZDOID actor, int number, ZDOID animal, long owner, bool accepted)
    {
        if (!_groups.TryGetValue(actor, out var group) || group.Number != number)
            return;
        var p = group.Animals.Find(x => x.Animal.m_uid == animal && x.Owner == owner);
        if (p == null)
            return;
        if (_settings.DebugLogging.ConfiguredEnabled && (!p.Accepted || !accepted))
            DiagnosticLog.WriteObservation(_log, "TameControls", _settings.DebugLogging, new LogTopic("owner_result"), $"request={number} actor={actor} animal={animal} target={group.Target} owner={owner} accepted={accepted}");
        if (accepted && p.Animal.GetOwner() == owner)
        {
            p.Accepted = true;
            p.LastAck = Time.unscaledTime;
        }
        else
            group.Animals.Remove(p);
    }

    private void Remove(Group g, Participant p)
    {
        g.Animals.Remove(p);
        SendOwner(g, p, TameMessage.Recall);
    }

    private void Finish(Group g)
    {
        _groups.Remove(g.Actor);
        if (_settings.DebugLogging.ConfiguredEnabled)
            DiagnosticLog.WriteObservation(_log, "TameControls", _settings.DebugLogging, new LogTopic("attack_ended"), $"actor={g.Actor} request={g.Number} target={g.Target} cancelled={g.Cancelling} pending_owners={g.Animals.Count}");
        bool unconfirmed = g.Cancelling && g.Animals.Count != 0;
        foreach (var p in g.Animals.ToArray())
            Remove(g, p);
        Reply(g.Peer, new(TameMessage.Result, g.Number, g.Actor, value: unconfirmed ? 3 : g.Reported ? 1 : 0));
    }

    private static void Reply(ZNetPeer? peer, TameControlsWire m)
    {
        if (peer == null)
            TameControlsClient.LocalReply(m);
        else if (peer.m_rpc.IsConnected())
            peer.m_rpc.Invoke(TameControlsWire.ToClient, m.Pack());
    }

    private void Feedback(ZNetPeer? peer, ZDOID actor, string text)
    {
        DiagnosticLog.Write(_log, "TameControls", text + " Player " + actor + ".");
        if (peer == null)
            Player.m_localPlayer?.Message(MessageHud.MessageType.TopLeft, text);
        else
            ZRoutedRpc.instance.InvokeRoutedRPC(peer.m_uid, actor, "Message", (int)MessageHud.MessageType.TopLeft, text, 0);
    }

    public void Dispose()
    {
        Current = null;
        foreach (var group in _groups.Values.ToArray())
            Finish(group);
        foreach (var c in _clients.Values)
        {
            if (c.Capable)
                Reply(c.Peer, new(TameMessage.Policy, value: 0));
            c.Peer.m_rpc.Unregister(TameControlsWire.ToHost);
        }

        _clients.Clear();
        _pets.Dispose();
        _combat.Dispose();
        _nearby.Dispose();
    }
}
