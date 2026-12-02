using System;
using System.Collections.Generic;
using UnityEngine;

namespace HeimKit.Core.Native;
// One explicit animal per request. Only a confirmed native saved value establishes a follower.
internal sealed class TamePetCommands : IDisposable
{
    private sealed class Binding
    {
        internal ZDOID Actor;
        internal ZNetPeer? Peer;
        internal string Expected = "";
        internal float Deadline;
        internal bool Pending, TravelHandlesFeedback;
    }

    private readonly Dictionary<ZDOID, Binding> _bindings = new();
    private readonly HashSet<ZDOID> _pending = new();
    private readonly List<ZDOID> _ids = new();
    private readonly Queue<(ZDOID Id, Binding Binding)> _inspection = new();
    private readonly Func<ZNetPeer?, ZDO?> _actor;
    private readonly Action<ZNetPeer?, ZDOID, string> _feedback;
    private readonly Action<ZNetPeer?, ZDOID, ZDOID, bool> _confirmed;
    internal TamePetCommands(Func<ZNetPeer?, ZDO?> actor, Action<ZNetPeer?, ZDOID, string> feedback, Action<ZNetPeer?, ZDOID, ZDOID, bool> confirmed)
    {
        _confirmed = confirmed;
        _actor = actor;
        _feedback = feedback;
        TameOrders.PetCommands = this;
    }

    internal bool Following(ZDOID animal, ZDOID actor) => _bindings.TryGetValue(animal, out var binding) && !binding.Pending &&
        binding.Actor == actor && binding.Expected.Length != 0 && _actor(binding.Peer)?.m_uid == actor;
    internal void Confirmed(ZNetPeer? peer, ZDOID actor, ZDOID animal, bool following) => _confirmed(peer, actor, animal, following);
    internal bool Pending(ZDOID animal) => _bindings.TryGetValue(animal, out var binding) && binding.Pending;
    internal void Toggle(ZNetPeer? peer, ZDO actor, ZDO animal)
    {
        var id = animal.m_uid;
        if (Pending(id) || TameOrders.TravelBusy?.Invoke(id) == true || _bindings.Count >= 512 && !_bindings.ContainsKey(id))
        {
            _feedback(peer, actor.m_uid, "Animal command is busy.");
            return;
        }

        string name = actor.GetString(ZDOVars.s_playerName);
        string saved = animal.GetString(ZDOVars.s_follow);
        if (saved.Length != 0 && saved != name || _bindings.TryGetValue(id, out var previous) && previous.Actor != actor.m_uid)
        {
            _feedback(peer, actor.m_uid, "This animal has another follower assignment.");
            return;
        }

        var travel = TameOrders.TravelPet;
        if (travel != null)
        {
            if (!travel(peer == null ? Player.m_localPlayer : null, peer, animal))
            {
                _feedback(peer, actor.m_uid, "Animal command unavailable.");
                return;
            }
        }
        else
            TameOrders.Send(animal.GetOwner(), id, actor.m_uid);
        _pending.Add(id);
        _bindings[id] = new Binding
        {
            Actor = actor.m_uid,
            Peer = peer,
            Pending = true,
            Expected = saved.Length == 0 ? name : "",
            Deadline = Time.unscaledTime + 5,
            TravelHandlesFeedback = travel != null
        };
    }

    internal void Tick(float now)
    {
        _ids.Clear();
        _ids.AddRange(_pending);
        int checks = Math.Min(16, _inspection.Count);
        for (int i = 0; i < checks; i++)
        {
            var entry = _inspection.Dequeue();
            if (_bindings.TryGetValue(entry.Id, out var binding) && ReferenceEquals(entry.Binding, binding) && !binding.Pending)
                _ids.Add(entry.Id);
        }

        foreach (var id in _ids)
        {
            if (!_bindings.TryGetValue(id, out var b))
                continue;
            var z = ZDOMan.instance.GetZDO(id);
            if (!TameOrders.Eligible(z) || _actor(b.Peer)?.m_uid != b.Actor)
            {
                _pending.Remove(id);
                _bindings.Remove(id);
                continue;
            }

            string saved = z!.GetString(ZDOVars.s_follow);
            if (!b.Pending)
            {
                if (saved != b.Expected)
                    _bindings.Remove(id);
                else
                    _inspection.Enqueue((id, b));
                continue;
            }

            bool confirmed = saved == b.Expected;
            if (!confirmed && now < b.Deadline)
                continue;
            _pending.Remove(id);
            b.Pending = false;
            if (!confirmed || b.Expected.Length == 0)
                _bindings.Remove(id);
            else
                _inspection.Enqueue((id, b));
            if (b.TravelHandlesFeedback) continue;
            if (confirmed)
                Confirmed(b.Peer, b.Actor, id, saved.Length != 0);
            else
                _feedback(b.Peer, b.Actor, "Pet order unconfirmed.");
        }
    }

    public void Dispose()
    {
        _bindings.Clear();
        _pending.Clear();
        _inspection.Clear();
        if (ReferenceEquals(TameOrders.PetCommands, this))
            TameOrders.PetCommands = null;
    }
}
