using BepInEx.Configuration;
using BepInEx.Logging;
using HeimKit.Configuration;

namespace HeimKit.Features.TameControls;
public sealed class TameControlsSettings
{
    public ConfigEntry<bool> Enabled { get; }
    public ConfigEntry<bool> DebugMode { get; }
    public DebugLoggingPolicy DebugLogging { get; }
    internal ConfigEntry<bool> ClientSupport { get; }
    public ConfigEntry<bool> Pet { get; }
    public ConfigEntry<bool> Attack { get; }

    public TameControlsSettings(ConfigFile config, ManualLogSource logger)
    {
        Enabled = config.Bind("TameControls", "Enabled", true, "Enable TameControls. File edits require a restart. HeimKit Settings applies changes live.");
        DebugMode = config.Bind("TameControls", "DebugMode", false, "Enable feature diagnostics through the shared debug policy.");
        ClientSupport = new ControlSettings(config).Enabled;
        Pet = config.Bind("TameControls", "PetFollowToggle", true, "Allow petting an adult tame to toggle following.");
        Attack = config.Bind("TameControls", "DirectedAttack", true, "Allow directed attack and extended asksvin defense for players who enable Directed attack on their client.");
        DebugLogging = DebugLoggingResolver.Resolve(config, "TameControls", DiagnosticsSettings.Bind(config), logger, DebugMode);
    }
}
