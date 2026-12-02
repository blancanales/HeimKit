using System;
using HeimKit.Core.Native;
using HeimKit.Core.World;

namespace HeimKit.Core.Players;
internal static class TameCommandIdentity
{
    internal static string? Local(IPlayerPresence presence, Player player, ZDO? record, bool allowInterior)
    {
        if (record == null)
            return "character_not_ready";
        if (!NativeCharacterHealth.IsAlive(record) || player.IsDead())
            return "character_not_alive";
        if (!PlayerWorldScope.Finite(player.transform.position))
            return "character_position_invalid";
        if (!allowInterior && Character.InInterior(player.transform.position))
            return "character_interior";
        string name = player.GetPlayerName();
        if (name.Length == 0 || record.GetString(ZDOVars.s_playerName) != name)
            return "character_name_mismatch";
        foreach (var peer in presence.Peers)
            if (peer.IsReady() && peer.m_playerName == name)
                return "player_name_ambiguous";
        return null;
    }

    internal static string? Remote(IPlayerPresence presence, ZNetPeer peer, out ZDO actor, bool allowInterior)
    {
        actor = null!;
        bool present = false;
        int names = 0;
        var peers = presence.Peers;
        for (int i = 0; i < peers.Count; i++)
        {
            if (ReferenceEquals(peers[i], peer))
                present = true;
            if (peers[i].IsReady() && string.Equals(peers[i].m_playerName, peer.m_playerName, StringComparison.Ordinal))
                names++;
        }

        if (!peer.IsReady() || !present)
            return "peer_not_ready";
        if (peer.m_characterID.IsNone())
            return "character_not_ready";
        var z = ZDOMan.instance.GetZDO(peer.m_characterID);
        if (z == null || !z.IsValid())
            return "character_missing";
        if (z.GetOwner() != peer.m_uid)
            return "character_owner_changed";
        if (!NativeCharacterHealth.IsAlive(z))
            return "character_not_alive";
        if (!PlayerWorldScope.Finite(z.GetPosition()))
            return "character_position_invalid";
        if (!allowInterior && Character.InInterior(z.GetPosition()))
            return "character_interior";
        if (string.IsNullOrEmpty(peer.m_playerName))
            return "player_name_unavailable";
        if (names != 1 || LocalName() == peer.m_playerName)
            return "player_name_ambiguous";
        // Native saved following resolves this character name, not the chat-supplied UserInfo.
        if (z.GetString(ZDOVars.s_playerName) != peer.m_playerName)
            return "character_name_mismatch";
        actor = z;
        return null;
    }

    internal static string? LocalName() => WorldSession.IsPlayerHosted(WorldSession.Identify(ZNet.instance)) ? Game.instance?.GetPlayerProfile()?.GetName() : null;
}
