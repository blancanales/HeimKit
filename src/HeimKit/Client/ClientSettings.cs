using System.IO;
using BepInEx.Configuration;
using UnityEngine;

namespace HeimKit.Client;

internal sealed class ClientSettings
{
    internal const string FileName = "heimkit.client.cfg";
    private readonly ConfigFile _file;
    internal ClientSettings(string directory)
    {
        _file = new ConfigFile(Path.Combine(directory, FileName), true);
        Pet = _file.Bind("TameControls", "PetFollowToggle", true, "Toggle follow when petting an eligible adult tame.");
        Attack = _file.Bind("TameControls", "DirectedAttack", true, "Enable the attack and recall shortcut and extended defense for asksvin following you.");
        AttackKey = _file.Bind("TameControls", "AttackKey", KeyCode.Y, "Order or cancel an attack. None disables the shortcut.");
        TraceControls = _file.Bind("Diagnostics", "TraceTameControls", false, "Trace local tame orders and owner responses.");
        MenuKey = _file.Bind("Client", "MenuKey", KeyCode.F7, "Open HeimKit Settings. None disables the menu.");
        PersonalMarkers = _file.Bind("SharedMap", "AutomaticMarkers", true, "Show nearby discoveries on this character’s map.");
        TraceHeimDefender = _file.Bind("Diagnostics", "TraceHeimDefender", false, "Record native Ballista target and ammo observations on this client.");
        TraceSharedMap = _file.Bind("Diagnostics", "TraceSharedMap", false, "Record automatic discoveries and table merges on this client.");
        TraceTameTravel = _file.Bind("Diagnostics", "TraceTameTravel", false,
            "Record TameTravel observations in this client’s log. Can be changed in F7.");
        TraceObjectInteractions = _file.Bind("Diagnostics", "TraceObjectInteractions", false,
            "Log sampled container interactions on this client. Can be changed in F7.");
    }

    internal ConfigEntry<bool> Pet { get; }
    internal ConfigEntry<bool> Attack { get; }
    internal ConfigEntry<KeyCode> AttackKey { get; }
    internal ConfigEntry<bool> TraceControls { get; }
    internal string ConfigPath => Path.GetFullPath(_file.ConfigFilePath);
    internal ConfigEntry<bool> PersonalMarkers { get; }
    internal ConfigEntry<bool> TraceHeimDefender { get; }
    internal ConfigEntry<bool> TraceSharedMap { get; }
    internal ConfigEntry<KeyCode> MenuKey { get; }
    internal ConfigEntry<bool> TraceTameTravel { get; }
    internal ConfigEntry<bool> TraceObjectInteractions { get; }
    internal ConfigEntry<bool> BindModule(string name) =>
        _file.Bind("Client." + name, "Enabled", true, "Enable this client module when allowed by the server.");
}
