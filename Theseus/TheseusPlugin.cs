using System;
using System.Linq;
using System.Reflection;
using Dalamud.Game.Command;
using Dalamud.Interface.Windowing;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using Theseus.Config;
using Theseus.Services.Duty;
using Frontier = Theseus.Services.Frontier;
using Theseus.Services.Ipc;
using Theseus.Services.Paths;
using Theseus.Services.Run;
using Theseus.Windows;
using Solver = Theseus.Services.Solver;
using Fleet = Theseus.Services.Fleet;
using Generation = Theseus.Services.Generation;
using Diag = Theseus.Services.Diagnostics;
using static Theseus.Service;

namespace Theseus;

/// <summary>
/// Theseus — automated dungeon running for multibox fleets.
///
/// <para>
/// He went into the labyrinth Daedalus built, killed what was inside, and used Ariadne's thread
/// to find his way back out. This plugin does the first two and treats the third as the feature
/// that matters: an interrupted run resumes where it stopped.
/// </para>
///
/// <para>Design and phased scope live in <c>theseus-plan.md</c> at the repo root (local-only).</para>
/// </summary>
public sealed class TheseusPlugin : IDalamudPlugin
{
    private const string CommandMain = "/theseus";
    private const string CommandShort = "/ts";

    public static string PluginVersion { get; } =
        Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "0.0.0";

    private readonly WindowSystem _windowSystem = new("Theseus");

    /// <summary>How close a peer has to be to where a gate leads for that gate to count as open.</summary>
    private const float PeerBeyondRadius = 6f;

    private readonly TheseusConfig _config;
    private readonly PluginPresence _presence;
    private readonly IObjectiveReader _objectiveReader;
    private readonly DutyLifecycle _dutyLifecycle;
    private readonly TheseusIpc _ipc;
    private readonly CharonReport _charonReport;
    private readonly DaedalusIpc _daedalusIpc;
    private readonly AriadneIpc _ariadneIpc;
    private readonly TargetService _targetService;
    private readonly PathStore _pathStore;
    private readonly DutyCatalog _dutyCatalog;
    private readonly Frontier.MapMarkerCatalog _mapMarkers;
    private readonly Frontier.ZoneOverrideStore _zoneOverrides;
    private readonly GameDutyEntryWorld _dutyEntryWorld;
    private readonly RunController _runController;
    private readonly Solver.SolverWiring _solver;
    private readonly Fleet.RelayClient _relay;
    private readonly Fleet.ClaimBoard _board;
    private readonly ConfigWindow _configWindow;
    private readonly RunWindow _runWindow;
    private readonly Windows.Dock.DockLayoutShare _dockLayout;
    private readonly DebugWindow _debugWindow;
    private readonly PathEditorWindow _pathEditorWindow;

    public TheseusPlugin(IDalamudPluginInterface pluginInterface)
    {
        // Create<T> constructs a T. It must be given the service holder, never this plugin —
        // see Service for why that distinction silently kills the client.
        pluginInterface.Create<Service>();

        _config = PluginInterface.GetPluginConfig() as TheseusConfig ?? new TheseusConfig();
        _presence = new PluginPresence(PluginInterface, () => _config.BossHandler, () => _config.NavSource);

        var objectiveReader = new ObjectiveReader(fault =>
            Log.Warning($"Objective read failed — falling back to position-only. {fault}"));
        _objectiveReader = objectiveReader;

        _dutyLifecycle = new DutyLifecycle(Service.DutyState, Condition, ClientState, Framework);
        _dutyLifecycle.RunEntered += key => Log.Information($"Entered duty {key}.");
        _dutyLifecycle.DutyCompleted += key => Log.Information($"Duty {key} cleared.");
        _dutyLifecycle.DutyWiped += key => Log.Information($"Duty {key} wiped.");

        _daedalusIpc = new DaedalusIpc(PluginInterface, message => Log.Warning(message));
        // Constructed here rather than inside GameStepWorld: the debug window reads it, and the
        // nav-source switch (config) will decide whether the run does. Nothing consumes its gates
        // yet, so today it is a probe — which is exactly what the migration's first in-game check
        // needs it to be.
        _ariadneIpc = new AriadneIpc(PluginInterface, message => Log.Warning(message));
        _targetService = new TargetService(Service.TargetManager, _daedalusIpc);

        var chat = new ChatCommandSender(message => Log.Warning(message));
        var bossMod = new BossModIpc(PluginInterface, chat.Send, message => Log.Warning(message));
        var minerva = new MinervaIpc(PluginInterface, message => Log.Warning(message));
        // What each event object is for, from the game's own sheet: mechanism, scenery, exit or
        // shortcut. Built before the world, which filters its scan through it.
        var eventObjects = new Frontier.EventObjectCatalog(DataManager, message => Log.Warning(message));
        var zoneLayout = new Generation.ZoneLayoutReader(DataManager, message => Log.Warning(message));

        var world = new GameStepWorld(
            ClientState, ObjectTable, PartyList, Condition, Service.GameGui, Service.GameConfig,
            new VnavIpc(PluginInterface, message => Log.Warning(message)),
            _ariadneIpc,
            () => _config.NavSource,
            bossMod,
            minerva,
            () => _config.BossHandler,
            () => _config.MinervaPreset,
            _daedalusIpc, _targetService, chat, message => Log.Information(message),
            eventObjects.RoleOf);


        _pathStore = new PathStore(
            System.IO.Path.Combine(PluginInterface.ConfigDirectory.FullName, "paths"),
            message => Log.Warning(message));

        _dutyCatalog = new DutyCatalog(DataManager, message => Log.Warning(message));
        _mapMarkers = new Frontier.MapMarkerCatalog(DataManager, message => Log.Warning(message));
        _zoneOverrides = new Frontier.ZoneOverrideStore(
            System.IO.Path.Combine(PluginInterface.ConfigDirectory.FullName, "zone-overrides.json"),
            message => Log.Warning(message));
        var trustRoster = new TrustRoster(DataManager, message => Log.Warning(message));
        _dutyEntryWorld = new GameDutyEntryWorld(
            Condition, Service.GameGui, _dutyLifecycle, trustRoster, message => Log.Warning(message));

        // The solver's perception, running beside the route executor: it classifies what the run
        // passes, discovers the edges the mesh refuses, and writes down what it learns — never
        // issuing a move. Nothing here decides anything yet; the arbiter and the loops come next.
        var configDir = PluginInterface.ConfigDirectory.FullName;
        var taxonomyPath = System.IO.Path.Combine(configDir, "taxonomy.json");
        var taxonomy = new Solver.Taxonomy(log: message => Log.Warning(message));
        taxonomy.Load(taxonomyPath);

        // Learned before perception could tell a mechanism from scenery: an exit, a barrier and a
        // marker were all filed as pickups. Every client cleans its own file on load.
        var forgotten = taxonomy.Forget(id => eventObjects.RoleOf(id) == Frontier.EventObjectRole.Mechanism);
        if (forgotten > 0)
        {
            taxonomy.Save(taxonomyPath);
            Log.Information($"Taxonomy: forgot {forgotten} object(s) the game says are not mechanisms.");
        }

        var gapLog = new Solver.GapLog(
            System.IO.Path.Combine(configDir, "gaps.jsonl"), log: message => Log.Warning(message));

        // One ghost cache for both halves: the model marks a ghosted object done, and the loop must
        // not pick what it already wrote off. Two caches would mean the loop retries its own ghosts.
        var ghosts = new Frontier.GhostCache();

        // The fleet layer: who is taking which object. Inert solo, and inert with no relay — every
        // claim is then granted locally and nothing is published.
        var relay = new Fleet.RelayClient(PluginInterface, Log);
        _relay = relay;
        var board = new Fleet.ClaimBoard(
            new Fleet.FleetRoster(world),
            relay,
            () => _dutyLifecycle.RunKey.ToString(),
            () => world.UtcNow,
            message => Log.Information(message));

        relay.OnMessage += board.NoteMessage;
        _board = board;

        var ledger = new Solver.GateLedger();
        board.PeerBeyond += key =>
        {
            if (Fleet.ClaimRelay.ParseGateKey(key) is not { } gate)
                return;

            if (ledger.PeerBeyondNear(gate.GateId, gate.Beyond))
                Log.Information($"Fleet: a peer is past the edge near ({gate.Beyond.X:0.#}, {gate.Beyond.Z:0.#}).");
        };

        var interactables = new Solver.InteractableLoop(new Solver.InteractableContext(
            taxonomy,
            ghosts,
            gapLog,
            () => _dutyLifecycle.RunKey.ToString(),
            () => _ariadneIpc.CurrentCacheKey,
            // A lever a locked gate is waiting on is the frontier, not an errand: it is wanted from
            // wherever the character happens to be standing.
            WantedByAGate: dataId => ledger.Gates.Any(g =>
                g.State == Solver.GateState.Locked && Solver.GateLedger.ObjectsNamedBy(g.Unlock).Contains(dataId)),
            Resolved: ledger.Resolved,
            IsFree: target => board.StateOf(target) != Fleet.ClaimState.Deferred,
            Claim: board.Claim,
            Done: board.Done,
            Log: message => Log.Information(message)));

        // A peer finishing an object is as good as this box finishing it (§1.4): the ledger stops
        // waiting on it, and the loop stops considering it.
        board.PeerDone += dataId =>
        {
            ledger.Resolved(dataId);
            interactables.NoteResolved(dataId);
        };

        var arbiter = new Solver.Arbiter(
            new Solver.CombatLoop(),
            interactables,
            new Solver.ExplorationLoop(() => ledger.Gates),
            () => world.Transit,
            // §2.5: an open, unpassed edge outranks a boss — the way on may be through it rather than
            // past the thing standing in the way.
            openGateWaiting: () => ledger.Gates.Any(g => g.State == Solver.GateState.Open));

        var frontierQuery = new Solver.ReachableFrontier(
            _ariadneIpc, () => world.PlayerPosition, message => Log.Warning(message));

        var solverRecordPath = System.IO.Path.Combine(configDir, "solver.json");
        var records = new Solver.SolverRecordStore(message => Log.Warning(message));
        records.Load(solverRecordPath);

        var watch = new Solver.PromotionWatch(
            records,
            gapLog,
            () => _dutyLifecycle.RunKey.ToString(),
            () => _ariadneIpc.CurrentCacheKey,
            message => Log.Information(message),
            solverRecordPath);

        Solver.SolverDriver? driver = null;

        var perception = new Solver.ShadowObserver(
            world, objectiveReader, taxonomy, taxonomyPath,
            ghosts, frontierQuery, ledger, gapLog, _ariadneIpc, arbiter,
            () => _dutyLifecycle.IsInDuty,
            () => _dutyLifecycle.RunKey.ToString(),
            message => Log.Information(message),
            promotion: watch,
            solverDriving: () => driver is { Status: Solver.SolverStatus.Driving });

        // The solver can drive when the user's switch is on and Ariadne is actually answering with a
        // grid. Anything less and the run keeps the driver it has today — failing open is the whole
        // point of the seam.
        Func<bool> usable = () => _config.SolverDrives && _ariadneIpc.IsConnected && frontierQuery.Grid is not null;

        var ladder = new Solver.LadderContext(
            // Rung 2, observation rather than messages: a peer standing where a locked edge leads
            // means the edge is open, and the party list already says where everybody is.
            FleetSweep: () =>
            {
                var peers = new Fleet.FleetRoster(world).Players.Where(m => !m.IsSelf).ToList();

                if (peers.Count == 0)
                    return 0;

                var opened = 0;

                foreach (var gate in ledger.Gates.Where(g => g.State == Solver.GateState.Locked).ToList())
                {
                    if (!peers.Any(p => System.Numerics.Vector3.Distance(p.Position, gate.Beyond) <= PeerBeyondRadius))
                        continue;

                    ledger.PeerBeyond(gate.Id);
                    opened++;
                }

                return opened;
            },
            RetryInteractables: interactables.RetryFailures,
            OverrideWaypoint: () => _zoneOverrides
                .Covering(_dutyLifecycle.RunKey.TerritoryId, world.PlayerPosition)?.To);

        driver = new Solver.SolverDriver(
            perception, arbiter, world, usable, ladder, message => Log.Information(message));

        _solver = new Solver.SolverWiring(perception, arbiter, driver, records, solverRecordPath, usable, watch);

        // §10 step 1: the measurement recorder. Change-driven, and its own file, because nothing in
        // a run ever reads it — it exists to be read by a person afterwards.
        var signals = new Diag.SignalRecorder(
            world, objectiveReader,
            () => _dutyLifecycle.RunKey.TerritoryId,
            () => _dutyLifecycle.IsInDuty,
            System.IO.Path.Combine(configDir, "signals.jsonl"),
            bossMod,
            minerva,
            message => Log.Warning(message));

        _runController = new RunController(
            _config, _dutyLifecycle, _objectiveReader, _pathStore,
            new StepExecutor(
                world,
                () => _config.MatchRouteToRole && world.IsTank,
                tuning: null,
                () => _config.LootChests,
                () => _config.LootChests && !_config.LootBossChestsOnly,
                objectiveReader.Read,
                () => _dutyLifecycle.Phase == DutyPhase.Completed),
            new DutyEntry(_dutyEntryWorld, () => _config.TrustParty),
            world, Framework, message => Log.Information(message),
            // The catalog holds dungeons only, so membership is the "may auto-start here" test.
            territory => _dutyCatalog.ByTerritory(territory) is not null,
            new Frontier.FrontierNavigator(world, _mapMarkers, _zoneOverrides, () => _config.LootChests),
            _solver,
            signals,
            // The zone files are read here, once per plan, and the planner asks Ariadne for the
            // walks between rooms. With no Ariadne every answer is "unavailable" and the plan
            // falls back to straight-line order.
            (territory, position) => new Generation.RoutePlanner(
                territory,
                zoneLayout.Read(territory),
                position,
                (from, to) => _ariadneIpc.PathfindDetailed(from, to, fly: false),
                () => _ariadneIpc.NavReady,
                () => DateTime.UtcNow,
                message => Log.Information(message)));

        // Published once the controller exists, so the gate never reports on a half-built run.
        // Daedalus reads a missing gate as idle, so appearing a moment late is harmless.
        _ipc = new TheseusIpc(PluginInterface,
            () => _runController.IsBusy,
            // Odysseus hands MSQ dungeons and trials here. Alone that means Duty Support, not Trust: the story's own
            // cast is what an MSQ duty wants, and it is the only option before Shadowbringers.
            cfc =>
            {
                if (!_runController.CanEnterDuty)
                    return false;
                // Same group check as the run window: a party queues through the Duty Finder rather
                // than walking a lone Duty Support entry past three waiting players.
                // The asking plugin reports its own run, so a clear of this one is not reported again.
                _runController.StartedByPlugin = true;
                _runController.Enter(cfc, _dutyCatalog.NameOf(cfc), trust: false);
                if (_runController.State != RunState.Entering)
                    _runController.StartedByPlugin = false;
                return _runController.State == RunState.Entering;
            },
            () => _config.Enabled && _runController.CanEnterDuty,
            // Argus, before it takes the character to the FC house: let this run finish, then stop.
            _runController.RequestStopAfterRun);

        // Cleared duties (runs the player started) and faults go to Charon, which passes them to
        // Styx for Discord.
        _charonReport = new CharonReport(PluginInterface);
        _runController.RunEnded += OnRunEnded;


        _pathEditorWindow = new PathEditorWindow(
            _pathStore,
            () => ClientState.TerritoryType,
            () => ObjectTable.LocalPlayer?.Position ?? System.Numerics.Vector3.Zero,
            _objectiveReader,
            step => _runController.StepOnce(step),
            () => _runController.State != RunState.Idle);

        _configWindow = new ConfigWindow(
            _config, SaveConfig, _presence, _pathStore,
            PathStore.DefaultAutoDutyDirectory(PluginInterface.ConfigDirectory),
            () => ClientState.TerritoryType,
            () => _pathEditorWindow.IsOpen = true);
        _runWindow = new RunWindow(
            _config, _presence, _objectiveReader, _runController, _dutyCatalog, _pathStore,
            OpenConfig, SaveConfig);
        _debugWindow = new DebugWindow(
            objectiveReader, _dutyLifecycle,
            () => world.DescribeNearby(40f),
            world.DescribeMovement,
            _ariadneIpc.Describe,
            _runController.DescribeShadow,
            _runController.DescribeSolver,
            _board.Describe,
            _runController.DescribeSignals,
            _runController.DescribeMovement,
            // Both agents, because which of them holds which system's roster is exactly the
            // question — reading one and assuming has been wrong twice.
            () => $"AgentDawn (opened by OpenDawn):\n{_runController.DescribeCompanionData(trust: true)}\n" +
                  $"AgentDawnStory (opened by OpenDawnStory):\n{_runController.DescribeCompanionData(trust: false)}");

        _configWindow.SendTestReport = () =>
        {
            _charonReport.Send(RunReport.Source, $"TEST - cleared a test dungeon in 14m 05s ({DateTime.Now:HH:mm:ss})");
            Log.Information($"Discord report (test): {_charonReport.LastResult}");
            return _charonReport.LastResult;
        };

        _windowSystem.AddWindow(_configWindow);
        _windowSystem.AddWindow(_runWindow);
        _windowSystem.AddWindow(_debugWindow);
        _windowSystem.AddWindow(_pathEditorWindow);

        // Minimized, the run window is a tab on the screen edge, laid out together with the tabs
        // of Daedalus (10), Charon (20), Odysseus (30) and Demeter (40) so none cover each other.
        // Any edge, any spot along it: dragging the tab there stores both.
        _dockLayout = new Windows.Dock.DockLayoutShare(PluginInterface, "Theseus", order: 50);
        _windowSystem.AddWindow(new Windows.Dock.EdgeDockWindow(
            [new Windows.Dock.EdgeDockWindow.Tab("main", "Theseus", () => true, _runWindow.DrawDocked, 340f, OpenMain)],
            _ => (_config.EdgeTabEdge, _config.EdgeTabAlong),
            (_, edge, along) =>
            {
                _config.EdgeTabEdge = edge;
                _config.EdgeTabAlong = along;
                SaveConfig();
            },
            _dockLayout,
            () => _config.MinimizedToTab && ClientState.IsLoggedIn));
        if (_config.MinimizedToTab)
            _runWindow.IsOpen = false;

        PluginInterface.UiBuilder.Draw += _windowSystem.Draw;
        PluginInterface.UiBuilder.OpenConfigUi += OpenConfig;
        PluginInterface.UiBuilder.OpenMainUi += OpenMain;

        CommandManager.AddHandler(CommandMain, new CommandInfo(OnCommand)
        {
            HelpMessage = "Open Theseus. \"/theseus config\" opens settings, \"/theseus debug\" the objective dump, \"/theseus paths\" the route editor.",
        });
        CommandManager.AddHandler(CommandShort, new CommandInfo(OnCommand)
        {
            HelpMessage = "Short alias for /theseus.",
        });

        Log.Information($"Theseus v{PluginVersion} loaded.");
    }

    private void OnRunEnded(RunEnd end)
    {
        if (RunReport.Text(end, _dutyCatalog.ByTerritory(end.TerritoryId)?.Name ?? string.Empty) is not { } text)
            return;
        _charonReport.Send(RunReport.Source, text);
        Log.Information($"Discord report: {_charonReport.LastResult}");
    }

    public void Dispose()
    {
        CommandManager.RemoveHandler(CommandMain);
        CommandManager.RemoveHandler(CommandShort);

        _relay.Dispose();

        PluginInterface.UiBuilder.Draw -= _windowSystem.Draw;
        PluginInterface.UiBuilder.OpenConfigUi -= OpenConfig;
        PluginInterface.UiBuilder.OpenMainUi -= OpenMain;

        _windowSystem.RemoveAllWindows();
        _dockLayout.Dispose();
        _runController.RunEnded -= OnRunEnded;
        _ipc.Dispose();
        _runController.Dispose();
        _dutyLifecycle.Dispose();
    }

    private void OnCommand(string command, string args)
    {
        switch (args.Trim().ToLowerInvariant())
        {
            case "config":
            case "settings":
                OpenConfig();
                break;
            case "debug":
                _debugWindow.IsOpen = true;
                break;
            case "paths":
                _pathEditorWindow.IsOpen = true;
                break;
            default:
                OpenMain();
                break;
        }
    }

    /// <summary>The ordinary window — out of the edge tab, if it was minimized there.</summary>
    private void OpenMain()
    {
        if (_config.MinimizedToTab)
        {
            _config.MinimizedToTab = false;
            SaveConfig();
        }

        _runWindow.IsOpen = true;
    }

    private void OpenConfig() => _configWindow.IsOpen = true;

    private void SaveConfig() => PluginInterface.SavePluginConfig(_config);
}
