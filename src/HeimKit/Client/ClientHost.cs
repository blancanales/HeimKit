using System;
using BepInEx.Logging;
using HeimKit.Core.Lifecycle;
using UnityEngine;

namespace HeimKit.Client;

internal sealed class ClientHost : IDisposable
{
    private readonly ClientLink _link;
    private readonly LocalWorldRuntime _local;
    private readonly ClientModuleHost _modules;
    private readonly ControlPanel _panel;
    private readonly Features.TameControls.TameControlsClient _tames;
    private readonly ClientTameTravelDiagnostics _travel;
    private readonly Features.HeimDefender.HeimDefenderClientDiagnostics _heimDefender;
    private readonly Features.SharedMap.SharedMapClient _map;
    private readonly ClientInteractionDiagnostics _interactions;
    private readonly ManualLogSource _log;

    internal ClientHost(GameObject owner, string configDirectory, string version, ManualLogSource log)
    {
        _log = log;
        var settings = new ClientSettings(configDirectory);
        _local = new LocalWorldRuntime(configDirectory, version, log);
        _link = new ClientLink(version, log, _local);
        _modules = new ClientModuleHost(settings, _link, log);
        _tames = new(settings, _link, log);
        _panel = new ControlPanel(owner, settings, _link, version, log);
        _heimDefender = new(settings.TraceHeimDefender,log);
        _map = new(settings, _link, log);
        _travel = new ClientTameTravelDiagnostics(settings.TraceTameTravel, log);
        _interactions = new ClientInteractionDiagnostics(settings.TraceObjectInteractions, log);
    }

    internal void Tick(float now)
    {
        _local.Tick(now);
        _link.Tick(now);
        if (_modules.HasModules) _modules.Tick(now);
        _map.Tick(now);
        _travel.Tick(now);
        _tames.Tick(now);
        _panel.Tick(now);
    }

    public void Dispose() =>
        ModuleCleanup.Run(_log, "HeimKit", _tames.Dispose, _map.Dispose, _heimDefender.Dispose, _travel.Dispose, _interactions.Dispose, _panel.Dispose, _modules.Dispose, _link.Dispose, _local.Dispose);
}
