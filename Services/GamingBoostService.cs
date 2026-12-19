using System.Diagnostics;
using System.IO;
using System.Management;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32;
using TyxovTools.Models;

namespace TyxovTools.Services;

/// <summary>
/// The Gaming Boost engine: the one place that decides what a tier actually
/// changes on this machine, applies it, and puts it back.
///
/// Safety model (mirrors the rest of Tyxov Tools):
///   - Nothing runs on its own. <see cref="BuildCatalogue"/> and
///     <see cref="BuildPlan"/> are read-only; only <see cref="Apply"/> changes
///     anything, and only for the actions the caller names.
///   - Every change is written down before it is made, in
///     <c>gaming-boost-backup.json</c>, so <see cref="Revert"/> can restore the
///     exact previous state — including "this value did not exist".
///   - Only Windows-supported switches are used: the active power plan, a short
///     named list of optional services, per-user game settings, and startup items
///     through the same backed-up store the Optimizer uses.
///   - No overclocking, no voltages, no memory clearing, no essential service and
///     no security component is ever touched, and the two things that are
///     deliberately not done are listed in the catalogue so the refusal is visible.
///   - Every change is logged to <c>gaming-boost.log</c>.
/// </summary>
public class GamingBoostService
{
    // ── Well-known power schemes (used when a name lookup fails) ─────────────
    private const string BalancedGuid         = "381b4222-f694-41f0-9685-ff5bb260df2e";
    private const string HighPerformanceGuid  = "8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c";
    private const string PowerSaverGuid       = "a1841308-3541-4fab-bc81-f71556f20b4a";
    private const string UltimatePerformanceGuid = "e9a42b02-d5df-448d-aa00-03f14749eb61";

    private const string ServicesKeyPath = @"SYSTEM\CurrentControlSet\Services";

    private readonly string _dataDir;
    private readonly StartupManagerService _startup;
    private readonly object _gate = new();

    public GamingBoostService(string? dataDirectory = null, StartupManagerService? startup = null)
    {
        _dataDir = dataDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TyxovTools");

        _startup = startup ?? new StartupManagerService(dataDirectory);
    }

    public string SnapshotPath => Path.Combine(_dataDir, "gaming-boost-backup.json");
    public string LogPath      => Path.Combine(_dataDir, "gaming-boost.log");

    public static bool IsElevated => StartupManagerService.IsElevated;

    // ═════════════════════════════════════════════════════════════════════════
    // Catalogue (read-only)
    // ═════════════════════════════════════════════════════════════════════════

    /// <summary>
    /// Every action, with its state on this machine right now. Read-only: nothing
    /// here changes a setting, so the list can be rebuilt at any moment.
    /// </summary>
    public IReadOnlyList<BoostItem> BuildCatalogue(PerformanceProfile profile, HardwareProfile hardware)
    {
        var snapshot    = LoadSnapshot();
        var recommended = BoostRecommendations.For(profile);
        var items       = new List<BoostItem>();

        foreach (BoostActionId id in Enum.GetValues<BoostActionId>())
        {
            var item = Describe(id, profile, hardware, snapshot, recommended.Contains(id));
            items.Add(item);
        }

        return items;
    }

    private BoostItem Describe(
        BoostActionId id,
        PerformanceProfile profile,
        HardwareProfile hardware,
        BoostSnapshot snapshot,
        bool isRecommended)
    {
        bool applied = snapshot.Actions.Contains(id.ToString());

        switch (id)
        {
            case BoostActionId.PowerPlan:
            {
                var (target, wasFallback) = ResolvePowerPlan(profile, hardware);
                string current = ActiveScheme()?.Name ?? "unknown";
                bool same      = ActiveSchemeIs(target);

                if (applied || same)
                {
                    string reason = applied
                        ? $"Applied: the “{current}” plan is active. Restoring puts the original plan back."
                        : $"Already active: this machine is on the “{current}” plan.";
                    return Row(id, "Power plan", $"Switch Windows to the “{target.Name}” plan",
                        $"Windows decides how aggressively the processor is allowed to clock and when to " +
                        $"park cores. The “{target.Name}” plan suits this machine's assessment."
                        + (wasFallback ? " The tier's own plan is not present on this system, so the closest available plan is used." : string.Empty),
                        BoostItemState.Applied, reason, isRecommended);
                }

                return Row(id, "Power plan", $"Switch Windows to the “{target.Name}” plan",
                    $"Changes the active power plan with powercfg. Currently “{current}”. " +
                    "The original plan is recorded and restored on revert. Nothing about the plan's " +
                    "individual settings is edited.",
                    BoostItemState.Ready, string.Empty, isRecommended);
            }

            case BoostActionId.StartupApps:
            {
                var heavy = HeavyStartupItems();

                if (applied)
                {
                    int count = snapshot.StartupItemIds.Count;
                    return Row(id, "Startup programs", "Stop the heavy programs that start with Windows",
                        "Programs that start with Windows keep running while you play. Each one stopped here is " +
                        "saved by the Optimizer's backup store and re-enabled on revert.",
                        BoostItemState.Applied,
                        $"Applied: {count} startup program(s) are stopped. Revert re-enables them.",
                        isRecommended);
                }

                if (heavy.Count == 0)
                {
                    return Row(id, "Startup programs", "Stop the heavy programs that start with Windows",
                        "Programs that start with Windows keep running while you play.",
                        BoostItemState.Unsupported,
                        "Nothing to trim: no known background-heavy program starts with Windows on this machine.",
                        isRecommended);
                }

                string list = string.Join(", ", heavy.Take(4).Select(e => e.Name))
                              + (heavy.Count > 4 ? $", +{heavy.Count - 4} more" : string.Empty);

                return Row(id, "Startup programs", $"Stop {heavy.Count} program(s) that start with Windows",
                    "Programs that start with Windows keep running while you play. Anything stopped is " +
                    "saved to a backup file first, and Revert puts every one of them back.",
                    BoostItemState.Ready,
                    $"Will stop: {list}.",
                    isRecommended);
            }

            case BoostActionId.OptionalServices:
            {
                var targets     = PresentServiceTargets(hardware);
                var unsupported = UnsupportedServiceTargets(hardware);

                if (targets.Count == 0)
                {
                    return Row(id, "Optional services", "Pause a short list of optional Windows services",
                        "Each service in this list is optional, is named in full before anything is changed, " +
                        "and is restored to its exact previous state on revert.",
                        BoostItemState.Unsupported,
                        unsupported.Count == 0
                            ? "None of the optional services this tool supports are installed on this machine."
                            : string.Join(" ", unsupported.Select(u => u.Reason)),
                        isRecommended);
                }

                if (!IsElevated)
                {
                    return Row(id, "Optional services", "Pause a short list of optional Windows services",
                        "Stopping a service and changing whether it starts automatically needs administrator " +
                        "rights. Run Tyxov Tools as administrator to use this.",
                        BoostItemState.NeedsAdministrator,
                        "Requires administrator: changing a service's start type is a machine-wide change.",
                        isRecommended);
                }

                bool alreadyOff = applied || targets.All(t => t.IsAlreadyStopped);
                string names    = string.Join(", ", targets.Select(t => t.Display));
                string extra    = unsupported.Count > 0
                    ? " " + string.Join(" ", unsupported.Select(u => u.Reason))
                    : string.Empty;

                if (alreadyOff)
                {
                    return Row(id, "Optional services", $"Pause {targets.Count} optional service(s)",
                        "Each service is optional and is restored to its exact previous state on revert.",
                        BoostItemState.Applied,
                        applied
                            ? $"Applied: {names} are stopped. Revert restores their original start type and state."
                            : $"Already stopped on this machine: {names}.",
                        isRecommended);
                }

                return Row(id, "Optional services", $"Pause {targets.Count} optional service(s)",
                    "Each service in this list is optional, is named in full before anything is changed, and is " +
                    "restored to its exact previous start type and running state on revert. No Windows or " +
                    "security service is ever touched. The service is set to Manual and stopped — not disabled — " +
                    "so Windows can still start it on demand.",
                    BoostItemState.Ready,
                    $"Will pause: {names}.{extra}",
                    isRecommended);
            }

            case BoostActionId.GameMode:
            {
                bool on = applied || ReadDword(RegistryHive.CurrentUser,
                                               @"Software\Microsoft\GameBar", "AutoGameModeEnabled") == 1;

                return Row(id, "Windows Game Mode", "Let Windows prioritise the running game",
                    "Game Mode tells Windows to hold back background work while a game is in the foreground. " +
                    "It is a per-user setting; the previous value is restored on revert.",
                    on ? BoostItemState.Applied : BoostItemState.Ready,
                    on ? "Applied: Game Mode is on for this user." : string.Empty,
                    isRecommended);
            }

            case BoostActionId.GameCapture:
            {
                bool off = applied || (!CaptureEnabled());

                return Row(id, "Background game capture", "Turn off the Game Bar's background recording",
                    "Background capture keeps a rolling buffer of your gameplay in memory and on disk, which " +
                    "costs GPU time and disk bandwidth. Turning it off means Game Bar clips are unavailable " +
                    "while boosted; the previous settings come back on revert.",
                    off ? BoostItemState.Applied : BoostItemState.Ready,
                    off ? "Applied: background capture is off." : string.Empty,
                    isRecommended);
            }

            case BoostActionId.VisualEffects:
            {
                bool off = applied || ReadDword(RegistryHive.CurrentUser,
                                                @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize",
                                                "EnableTransparency") == 0;

                return Row(id, "Window transparency", "Turn off transparency effects",
                    "Translucent windows make the desktop compositor do more blending work every frame. On a " +
                    "machine with integrated or older graphics that is measurable; on a strong GPU it is not. " +
                    "Cosmetic only, and restored on revert.",
                    off ? BoostItemState.Applied : BoostItemState.Ready,
                    off ? "Applied: transparency is off for this user." : string.Empty,
                    isRecommended);
            }

            case BoostActionId.StandbyMemory:
                return Row(id, "Memory clearing", "Not performed by this tool",
                    "Some utilities “free” memory by emptying the standby list or forcing working sets out. " +
                    "Windows uses that memory as a cache on purpose: clearing it causes a paging storm and " +
                    "makes the next few minutes slower, not faster.",
                    BoostItemState.Unsupported,
                    "Deliberately not implemented: freeing memory means trimming what starts with Windows and " +
                    "stopping optional services, not throwing away the cache Windows built.",
                    isRecommended: false);

            case BoostActionId.Overclocking:
                return Row(id, "Overclocking", "Never performed by this tool",
                    "This tool never changes processor or graphics clocks, power limits or voltages. Those " +
                    "changes depend on the specific silicon, can damage hardware, and cannot be undone by a " +
                    "backup file.",
                    BoostItemState.Unsupported,
                    "Deliberately not implemented. Use the graphics driver's own tooling if you want to " +
                    "overclock, where the limits are enforced by the hardware vendor.",
                    isRecommended: false);

            default:
                return Row(id, "Unknown action", string.Empty, string.Empty,
                    BoostItemState.Unsupported, "Not supported.", isRecommended);
        }
    }

    private static BoostItem Row(
        BoostActionId id, string title, string summary, string detail,
        BoostItemState state, string reason, bool isRecommended)
        => new(id, title, summary, detail, state, reason, isRecommended);

    // ═════════════════════════════════════════════════════════════════════════
    // Plan (read-only) — what Apply would do, in plain sentences
    // ═════════════════════════════════════════════════════════════════════════

    public sealed record BoostPlanStep(string Title, string Change, bool WillChange, string Reason);

    /// <summary>
    /// Turns a set of actions into the exact list the user is about to agree to.
    /// Steps that are already satisfied are included with <c>WillChange = false</c>,
    /// so the confirmation never hides a no-op or claims one.
    /// </summary>
    public IReadOnlyList<BoostPlanStep> BuildPlan(
        IEnumerable<BoostActionId> actions, PerformanceProfile profile, HardwareProfile hardware)
    {
        var catalogue = BuildCatalogue(profile, hardware).ToDictionary(i => i.Id);
        var steps     = new List<BoostPlanStep>();

        foreach (BoostActionId id in actions)
        {
            if (!catalogue.TryGetValue(id, out var item)) continue;

            steps.Add(new BoostPlanStep(item.Title, item.Summary, item.IsReady, item.StateReason));
        }

        return steps;
    }

    // ═════════════════════════════════════════════════════════════════════════
    // Apply
    // ═════════════════════════════════════════════════════════════════════════

    public sealed record BoostOutcome(bool Ok, string Message, IReadOnlyList<string> Changes);

    /// <summary>
    /// Applies the named actions and records everything needed to undo them.
    /// Each action is attempted independently: one refusal (a missing service,
    /// an elevated-only change) does not stop the rest, and every attempt is
    /// reported in <see cref="BoostOutcome.Changes"/>.
    /// </summary>
    public BoostOutcome Apply(
        IReadOnlyCollection<BoostActionId> actions, PerformanceProfile profile, HardwareProfile hardware)
    {
        var changes = new List<string>();
        var snapshot = LoadSnapshot();
        var failures = new List<string>();

        snapshot.Profile   = profile.ToString();
        snapshot.AppliedAt = DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss zzz");

        foreach (BoostActionId id in actions)
        {
            try
            {
                string? note = id switch
                {
                    BoostActionId.PowerPlan        => ApplyPowerPlan(profile, hardware, snapshot, changes, failures),
                    BoostActionId.StartupApps      => ApplyStartupTrim(snapshot, changes, failures),
                    BoostActionId.OptionalServices => ApplyOptionalServices(hardware, snapshot, changes, failures),
                    BoostActionId.GameMode         => ApplyRegistry(
                        id, RegistryHive.CurrentUser, @"Software\Microsoft\GameBar", "AutoGameModeEnabled",
                        1, snapshot, changes, "Game Mode turned on"),
                    BoostActionId.GameCapture      => ApplyGameCapture(snapshot, changes, failures),
                    BoostActionId.VisualEffects    => ApplyRegistry(
                        id, RegistryHive.CurrentUser,
                        @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "EnableTransparency",
                        0, snapshot, changes, "Window transparency turned off"),
                    _ => null,
                };

                if (note is not null)
                {
                    snapshot.Actions.Add(id.ToString());
                    Log("APPLY", id.ToString(), note);
                }
            }
            catch (Exception ex)
            {
                failures.Add($"{id}: {ex.Message}");
                Log("APPLY", id.ToString(), "failed: " + ex.Message);
            }
        }

        snapshot.Actions = snapshot.Actions.Distinct().ToList();
        SaveSnapshot(snapshot);

        if (failures.Count > 0)
            return new BoostOutcome(false,
                "Some changes could not be applied: " + string.Join("; ", failures), changes);

        return new BoostOutcome(true, changes.Count == 0
            ? "Nothing needed changing — the machine is already in that state."
            : $"Applied {changes.Count} change(s). Everything here can be reverted.",
            changes);
    }

    /// <summary>Reverts one action, or every recorded action when <paramref name="only"/> is null.</summary>
    public BoostOutcome Revert(BoostActionId? only = null)
    {
        var snapshot = LoadSnapshot();
        var changes  = new List<string>();
        var failures = new List<string>();

        var targets = only is null
            ? snapshot.Actions.Select(a => Enum.TryParse<BoostActionId>(a, out var id) ? id : (BoostActionId?)null)
                              .Where(id => id is not null).Select(id => id!.Value).ToList()
            : new List<BoostActionId> { only.Value };

        // Reverse order: the last thing applied is the first thing undone.
        foreach (BoostActionId id in targets.AsEnumerable().Reverse())
        {
            try
            {
                switch (id)
                {
                    case BoostActionId.PowerPlan:
                        if (snapshot.PowerPlanGuid.Length > 0)
                        {
                            if (SetActiveScheme(snapshot.PowerPlanGuid, out string powerError))
                            {
                                changes.Add("Power plan restored to the original scheme");
                                snapshot.PowerPlanGuid = string.Empty;
                            }
                            else
                            {
                                failures.Add("power plan: " + powerError);
                            }
                        }
                        break;

                    case BoostActionId.StartupApps:
                        foreach (string itemId in snapshot.StartupItemIds.ToList())
                        {
                            if (ReEnableStartupItem(itemId, out string startupError))
                            {
                                changes.Add("Startup program re-enabled: " + itemId);
                                snapshot.StartupItemIds.Remove(itemId);
                            }
                            else
                            {
                                failures.Add("startup item: " + startupError);
                            }
                        }
                        break;

                    case BoostActionId.OptionalServices:
                        foreach (var service in snapshot.Services.ToList())
                        {
                            if (RestoreService(service, out string serviceError))
                            {
                                changes.Add($"Service restored: {service.Name}");
                                snapshot.Services.Remove(service);
                            }
                            else
                            {
                                failures.Add($"{service.Name}: {serviceError}");
                            }
                        }
                        break;

                    case BoostActionId.GameMode:
                    case BoostActionId.GameCapture:
                    case BoostActionId.VisualEffects:
                        foreach (var record in snapshot.Registry.Where(r => r.Action == id.ToString()).ToList())
                        {
                            if (RestoreRegistry(record, out string registryError))
                            {
                                changes.Add($"Setting restored: {record.Name}");
                                snapshot.Registry.Remove(record);
                            }
                            else
                            {
                                failures.Add($"{record.Name}: {registryError}");
                            }
                        }
                        break;
                }

                snapshot.Actions.Remove(id.ToString());
                Log("REVERT", id.ToString(), "ok");
            }
            catch (Exception ex)
            {
                failures.Add($"{id}: {ex.Message}");
                Log("REVERT", id.ToString(), "failed: " + ex.Message);
            }
        }

        // Any snapshot records left behind belong to an action that could not be
        // undone; keep them so a later revert can finish the job.
        if (snapshot.Actions.Count == 0 && snapshot.Registry.Count == 0
            && snapshot.Services.Count == 0 && snapshot.StartupItemIds.Count == 0)
        {
            DeleteSnapshot();
        }
        else
        {
            SaveSnapshot(snapshot);
        }

        if (failures.Count > 0)
            return new BoostOutcome(false, "Some settings could not be restored: " + string.Join("; ", failures), changes);

        return new BoostOutcome(true,
            changes.Count == 0 ? "Nothing was applied, so nothing needed restoring." : "Original settings restored.",
            changes);
    }

    /// <summary>True when a boost is currently applied and could be reverted.</summary>
    public bool HasAppliedChanges
    {
        get
        {
            var snapshot = LoadSnapshot();
            return snapshot.Actions.Count > 0
                   || snapshot.Registry.Count > 0
                   || snapshot.Services.Count > 0
                   || snapshot.StartupItemIds.Count > 0;
        }
    }

    /// <summary>One line describing what is currently applied, for the panel header.</summary>
    public string AppliedSummary
    {
        get
        {
            var snapshot = LoadSnapshot();
            if (snapshot.Actions.Count == 0) return "No boost applied";

            string when = snapshot.AppliedAt.Length > 0 ? $" since {snapshot.AppliedAt}" : string.Empty;
            return $"{snapshot.Actions.Count} change(s) applied{when}";
        }
    }

    /// <summary>The most recent log lines, newest last. Read-only.</summary>
    public IReadOnlyList<string> RecentLog(int maxLines = 40)
    {
        try
        {
            if (!File.Exists(LogPath)) return Array.Empty<string>();

            var lines = File.ReadLines(LogPath).ToList();
            return lines.Count <= maxLines ? lines : lines.GetRange(lines.Count - maxLines, maxLines);
        }
        catch { return Array.Empty<string>(); }
    }

    // ═════════════════════════════════════════════════════════════════════════
    // Action implementations
    // ═════════════════════════════════════════════════════════════════════════

    private string? ApplyPowerPlan(
        PerformanceProfile profile, HardwareProfile hardware,
        BoostSnapshot snapshot, List<string> changes, List<string> failures)
    {
        var (target, _) = ResolvePowerPlan(profile, hardware);
        string? current = ActiveScheme()?.Guid;

        if (current is not null && current.Equals(target.Guid, StringComparison.OrdinalIgnoreCase))
            return null;   // already on the plan this tier wants

        if (snapshot.PowerPlanGuid.Length == 0 && current is not null)
            snapshot.PowerPlanGuid = current;

        if (!SetActiveScheme(target.Guid, out string error))
        {
            failures.Add("power plan: " + error);
            return null;
        }

        changes.Add($"Power plan switched to “{target.Name}”");
        return $"set active scheme = {target.Guid} ({target.Name})";
    }

    private string? ApplyStartupTrim(BoostSnapshot snapshot, List<string> changes, List<string> failures)
    {
        var heavy = HeavyStartupItems();
        var done  = new List<string>();

        foreach (var entry in heavy)
        {
            if (!snapshot.StartupItemIds.Contains(entry.Id, StringComparer.OrdinalIgnoreCase)
                && !snapshot.StartupItemIds.Contains(entry.Id, StringComparer.OrdinalIgnoreCase))
            {
                // Recorded before the change: if the change fails there is nothing
                // to restore, and the id is removed again below.
                snapshot.StartupItemIds.Add(entry.Id);
            }

            if (!_startup.SetEnabled(entry, enabled: false, out string error))
            {
                if (snapshot.StartupItemIds.Remove(entry.Id))
                {
                    // Nothing was changed for this item (for example an all-users
                    // entry without administrator rights): do not claim otherwise.
                }

                failures.Add($"{entry.Name}: {error}");
                continue;
            }

            done.Add(entry.Name);
            changes.Add($"Startup program stopped: {entry.Name}");
        }

        return done.Count == 0 ? null : $"disabled startup: {string.Join(", ", done)}";
    }

    private string? ApplyOptionalServices(
        HardwareProfile hardware, BoostSnapshot snapshot, List<string> changes, List<string> failures)
    {
        if (!IsElevated)
        {
            failures.Add("optional services: administrator rights are required");
            return null;
        }

        var done = new List<string>();

        foreach (var target in PresentServiceTargets(hardware))
        {
            if (target.IsAlreadyStopped) continue;

            var record = new ServiceRecord
            {
                Name        = target.Name,
                Action      = BoostActionId.OptionalServices.ToString(),
                StartType   = ReadServiceStartType(target.Name),
                WasRunning  = IsServiceRunning(target.Name),
            };

            if (!snapshot.Services.Any(s => s.Name.Equals(record.Name, StringComparison.OrdinalIgnoreCase)))
                snapshot.Services.Add(record);

            if (!PauseService(record, out string error))
            {
                snapshot.Services.RemoveAll(s => s.Name.Equals(record.Name, StringComparison.OrdinalIgnoreCase));
                failures.Add($"{target.Display}: {error}");
                continue;
            }

            done.Add(target.Display);
            changes.Add($"Service paused: {target.Display}");
        }

        return done.Count == 0 ? null : $"paused services: {string.Join(", ", done)}";
    }

    private string? ApplyGameCapture(
        BoostSnapshot snapshot, List<string> changes, List<string> failures)
    {
        var applied = new List<string>();

        string? a = ApplyRegistry(
            BoostActionId.GameCapture, RegistryHive.CurrentUser,
            @"System\GameConfigStore", "GameDVR_Enabled", 0, snapshot, changes, "Background capture turned off");

        if (a is not null) applied.Add(a);

        string? b = ApplyRegistry(
            BoostActionId.GameCapture, RegistryHive.CurrentUser,
            @"Software\Microsoft\Windows\CurrentVersion\GameDVR", "AppCaptureEnabled", 0,
            snapshot, changes, "App capture turned off");

        if (b is not null) applied.Add(b);

        if (applied.Count == 0) return null;

        return string.Join("; ", applied);
    }

    /// <summary>
    /// Writes one DWORD, recording the previous state first. Returns null when the
    /// value already matches, so an apply never claims a change it did not make.
    /// </summary>
    private string? ApplyRegistry(
        BoostActionId action, RegistryHive hive, string path, string name, int value,
        BoostSnapshot snapshot, List<string> changes, string description)
    {
        ReadRegistry(hive, path, name, out bool existed, out string? raw, out int kind);

        if (existed && int.TryParse(raw, out int current) && current == value)
            return null;

        bool alreadyRecorded = snapshot.Registry.Any(
            r => r.Action == action.ToString()
                 && r.Path.Equals(path, StringComparison.OrdinalIgnoreCase)
                 && r.Name.Equals(name, StringComparison.OrdinalIgnoreCase));

        if (!alreadyRecorded)
        {
            snapshot.Registry.Add(new RegistryRecord
            {
                Action  = action.ToString(),
                Hive    = hive.ToString(),
                Path    = path,
                Name    = name,
                Existed = existed,
                Kind    = kind,
                Value   = raw ?? string.Empty,
            });
        }

        using var baseKey = RegistryKey.OpenBaseKey(hive, RegistryView.Default);
        using var key     = baseKey.CreateSubKey(path, writable: true)
                            ?? throw new InvalidOperationException($"The registry key {path} could not be opened for writing.");

        key.SetValue(name, value, RegistryValueKind.DWord);

        changes.Add(description);
        return $"set {path}\\{name} = {value}";
    }

    // ═════════════════════════════════════════════════════════════════════════
    // Power plans
    // ═════════════════════════════════════════════════════════════════════════

    private sealed record PowerScheme(string Guid, string Name);

    /// <summary>
    /// The power plan this tier wants. Higher tiers ask for plans that may not
    /// exist on a given machine (Ultimate Performance is not present unless
    /// someone created it), so a fallback is always available and reported.
    /// </summary>
    private static (PowerScheme Scheme, bool WasFallback) ResolvePowerPlan(
        PerformanceProfile profile, HardwareProfile hardware)
    {
        var schemes = ListSchemes();

        PowerScheme? Find(params string[] needles)
        {
            foreach (string needle in needles)
            {
                var hit = schemes.FirstOrDefault(s => s.Name.Contains(needle, StringComparison.OrdinalIgnoreCase));
                if (hit is not null) return hit;
            }

            return null;
        }

        PowerScheme FromGuidOrNull(string guid, string name)
            => schemes.FirstOrDefault(s => s.Guid.Equals(guid, StringComparison.OrdinalIgnoreCase))
               ?? new PowerScheme(guid, name);

        bool portable = hardware.IsPortable;

        switch (profile)
        {
            case PerformanceProfile.VeryLowEnd:
            case PerformanceProfile.LowEnd:
                return (Find("power saver", "Power Saver") ?? FromGuidOrNull(PowerSaverGuid, "Power saver"), false);

            case PerformanceProfile.Balanced:
                return (Find("balanced") ?? FromGuidOrNull(BalancedGuid, "Balanced"), false);

            case PerformanceProfile.Performance:
                // On battery, "High performance" is a healthier recommendation than
                // the Ultimate plan, which pins clocks and drains the pack.
                return (Find(portable ? "high performance" : "high performance", "High performance")
                        ?? FromGuidOrNull(HighPerformanceGuid, "High performance"), false);

            default:
                var ultimate = Find("ultimate performance");
                if (ultimate is not null) return (ultimate, false);

                var high = Find("high performance") ?? FromGuidOrNull(HighPerformanceGuid, "High performance");
                return (high, true);
        }
    }

    private static List<PowerScheme> ListSchemes()
    {
        var schemes = new List<PowerScheme>();

        if (!RunProcess("powercfg.exe", "/list", out string output, out _)) return schemes;

        foreach (Match match in Regex.Matches(output, @"GUID:\s*(?<guid>[0-9a-fA-F-]{36})\s*\((?<name>[^)]*)\)"))
            schemes.Add(new PowerScheme(match.Groups["guid"].Value, match.Groups["name"].Value.Trim()));

        return schemes;
    }

    private static PowerScheme? ActiveScheme()
    {
        if (!RunProcess("powercfg.exe", "/getactivescheme", out string output, out _)) return null;

        var match = Regex.Match(output, @"GUID:\s*(?<guid>[0-9a-fA-F-]{36})\s*\((?<name>[^)]*)\)");
        return match.Success
            ? new PowerScheme(match.Groups["guid"].Value, match.Groups["name"].Value.Trim())
            : null;
    }

    private static bool ActiveSchemeIs(PowerScheme scheme)
        => ActiveScheme() is { } active
           && active.Guid.Equals(scheme.Guid, StringComparison.OrdinalIgnoreCase);

    private static bool SetActiveScheme(string guid, out string error)
    {
        error = string.Empty;

        if (RunProcess("powercfg.exe", $"/setactive {guid}", out _, out string stderr)) return true;

        error = string.IsNullOrWhiteSpace(stderr)
            ? "Windows refused the power plan change. Running Tyxov Tools as administrator usually fixes this."
            : stderr.Trim();

        return false;
    }

    // ═════════════════════════════════════════════════════════════════════════
    // Optional services
    // ═════════════════════════════════════════════════════════════════════════

    private sealed record ServiceTarget(string Name, string Display, string Why, bool RequiresSsd, bool IsAlreadyStopped);

    /// <summary>
    /// The complete list of services this tool will ever pause. Every entry is
    /// optional for gaming, is named on screen before the change, and is set to
    /// Manual rather than Disabled so Windows can still start it if something
    /// asks for it.
    /// </summary>
    private static readonly (string Name, string Display, string Why)[] OptionalServiceCatalog =
    {
        ("WSearch",       "Windows Search",  "Indexes your files so search is instant. Pausing it costs slower searches and nothing else."),
        ("SysMain",       "SysMain",         "Pre-loads programs you use often. Worth having on a mechanical drive, redundant on an SSD."),
        ("Spooler",       "Print Spooler",   "Holds print jobs. Only pause it if you are not printing while you play."),
        ("RemoteRegistry","Remote Registry", "Lets other machines read this PC's registry. Off by default on modern Windows; safe to keep off."),
        ("Fax",           "Fax",             "Legacy fax support that almost nothing uses."),
    };

    private static IReadOnlyList<ServiceTarget> PresentServiceTargets(HardwareProfile hardware)
    {
        var list = new List<ServiceTarget>();

        foreach (var (name, display, why) in OptionalServiceCatalog)
        {
            if (!ServiceExists(name)) continue;

            bool ssdDependent = name.Equals("SysMain", StringComparison.OrdinalIgnoreCase);

            // SysMain helps on a mechanical drive; pausing it there would be a
            // downgrade dressed up as an optimisation.
            if (ssdDependent && hardware.Storage == StorageKind.HardDisk) continue;

            bool stopped = !IsServiceRunning(name) && ReadServiceStartType(name) >= 3;

            list.Add(new ServiceTarget(name, display, why, RequiresSsd: ssdDependent, IsAlreadyStopped: stopped));
        }

        return list;
    }

    /// <summary>Services that are installed but deliberately left alone, with the reason.</summary>
    private static IReadOnlyList<(string Name, string Reason)> UnsupportedServiceTargets(HardwareProfile hardware)
    {
        var list = new List<(string, string)>();

        if (hardware.Storage == StorageKind.HardDisk && ServiceExists("SysMain"))
        {
            list.Add(("SysMain",
                "SysMain is left running on purpose: this system drive is mechanical, where its prefetching is a real help."));
        }

        if (!IsElevated)
            list.Add(("All", "Changing a service's start type needs administrator rights."));

        return list;
    }

    private static bool ServiceExists(string name)
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey($@"{ServicesKeyPath}\{name}");
            return key is not null;
        }
        catch { return false; }
    }

    private static int ReadServiceStartType(string name)
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey($@"{ServicesKeyPath}\{name}");
            object? value = key?.GetValue("Start");
            return value is null ? -1 : Convert.ToInt32(value);
        }
        catch { return -1; }
    }

    /// <summary>
    /// Service state through WMI rather than System.ServiceProcess, so the tool
    /// carries no extra dependency. Returns null when the service cannot be read.
    /// </summary>
    private static string? ReadServiceState(string name)
    {
        try
        {
            using var searcher = new ManagementObjectSearcher(
                $"SELECT State FROM Win32_Service WHERE Name = '{name}'");

            foreach (ManagementObject obj in searcher.Get())
                return obj["State"]?.ToString();
        }
        catch { }

        return null;
    }

    private static bool IsServiceRunning(string name)
        => string.Equals(ReadServiceState(name), "Running", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Starts or stops a service and waits (briefly) for the state to settle.
    /// "Already running"/"already stopped" are treated as success; anything else
    /// is reported rather than forced.
    /// </summary>
    private static bool ControlService(string name, string method, string targetState, out string error)
    {
        error = string.Empty;

        try
        {
            using var searcher = new ManagementObjectSearcher(
                $"SELECT * FROM Win32_Service WHERE Name = '{name}'");

            foreach (ManagementObject obj in searcher.Get())
            {
                using var result = obj.InvokeMethod(method, null, null);
                uint code = result is null ? 0u : Convert.ToUInt32(result["ReturnValue"]);

                // 0 = accepted, 10 = already running, 5 = already stopped.
                if (code is not (0 or 5 or 10))
                {
                    error = $"Windows returned code {code} when asked to change the service state";
                    return false;
                }

                for (int i = 0; i < 40; i++)
                {
                    if (string.Equals(ReadServiceState(name), targetState, StringComparison.OrdinalIgnoreCase))
                        return true;

                    Thread.Sleep(500);
                }

                error = $"the service did not reach the {targetState} state in time";
                return false;
            }

            error = "the service could not be found";
            return false;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    /// <summary>Sets the service to Manual and stops it. Reversible through <see cref="RestoreService"/>.</summary>
    private static bool PauseService(ServiceRecord record, out string error)
    {
        error = string.Empty;

        try
        {
            using (var key = Registry.LocalMachine.OpenSubKey($@"{ServicesKeyPath}\{record.Name}", writable: true))
            {
                if (key is null)
                {
                    error = "the service key could not be opened for writing";
                    return false;
                }

                key.SetValue("Start", 3, RegistryValueKind.DWord);   // 3 = Manual
            }

            if (record.WasRunning && !ControlService(record.Name, "StopService", "Stopped", out string stopError))
            {
                // The start type is already Manual, which is the durable part of
                // the change; a service that will not stop is reported, not forced.
                error = "the start type was changed but the service did not stop: " + stopError;
                return false;
            }

            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    /// <summary>Puts the service back exactly as it was found.</summary>
    private static bool RestoreService(ServiceRecord record, out string error)
    {
        error = string.Empty;

        try
        {
            if (record.StartType >= 0)
            {
                using var key = Registry.LocalMachine.OpenSubKey($@"{ServicesKeyPath}\{record.Name}", writable: true);
                if (key is null)
                {
                    error = "the service key could not be opened for writing";
                    return false;
                }

                key.SetValue("Start", record.StartType, RegistryValueKind.DWord);
            }

            if (record.WasRunning && !IsServiceRunning(record.Name)
                && !ControlService(record.Name, "StartService", "Running", out string startError))
            {
                error = "the start type was restored but the service did not start: " + startError;
                return false;
            }

            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    // ═════════════════════════════════════════════════════════════════════════
    // Startup items
    // ═════════════════════════════════════════════════════════════════════════

    /// <summary>
    /// Names of programs that are commonly heavy at sign-in. Only these are ever
    /// offered, and the exact list is shown before anything is stopped — the tool
    /// does not sweep a machine's startup items on a guess.
    /// </summary>
    private static readonly string[] HeavyStartupNames =
    {
        "onedrive", "microsoftteams", "teams", "discord", "spotify", "dropbox",
        "googledrive", "google drive", "adobe", "acrobat", "creative cloud",
        "itunes", "quicktime", "slack", "zoom", "skype", "telegram", "whatsapp",
        "evernote", "cortana", "yourphone", "phone link", "nvidia web helper",
        "geforce experience", "ubisoft connect", "origin", "ea desktop",
        "wallpaper engine", "msi afterburner", "rainmeter",
    };

    /// <summary>Enabled startup items whose name matches the known-heavy list, heaviest first.</summary>
    private IReadOnlyList<StartupEntry> HeavyStartupItems()
    {
        try
        {
            return _startup.Discover()
                .Where(e => e.Enabled)
                .Where(e => HeavyStartupNames.Any(h =>
                    e.Name.Contains(h, StringComparison.OrdinalIgnoreCase)
                    || e.Command.Contains(h, StringComparison.OrdinalIgnoreCase)))
                .OrderBy(e => e.Name, StringComparer.CurrentCultureIgnoreCase)
                .ToList();
        }
        catch
        {
            // An unreadable startup store simply means nothing is offered here.
            return Array.Empty<StartupEntry>();
        }
    }

    private bool ReEnableStartupItem(string id, out string error)
    {
        error = string.Empty;

        try
        {
            var entry = _startup.Discover().FirstOrDefault(e => e.Id.Equals(id, StringComparison.OrdinalIgnoreCase));

            if (entry is null)
            {
                error = "the startup item is no longer known";
                return false;
            }

            return _startup.SetEnabled(entry, enabled: true, out error);
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    // ═════════════════════════════════════════════════════════════════════════
    // Registry helpers
    // ═════════════════════════════════════════════════════════════════════════

    private static void ReadRegistry(
        RegistryHive hive, string path, string name,
        out bool existed, out string? rawValue, out int kind)
    {
        existed  = false;
        rawValue = null;
        kind     = (int)RegistryValueKind.DWord;

        try
        {
            using var baseKey = RegistryKey.OpenBaseKey(hive, RegistryView.Default);
            using var key     = baseKey.OpenSubKey(path);

            object? value = key?.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
            if (value is null) return;

            existed  = true;
            rawValue = value.ToString();
            kind     = (int)(key?.GetValueKind(name) ?? RegistryValueKind.DWord);
        }
        catch { }
    }

    private static int? ReadDword(RegistryHive hive, string path, string name)
    {
        ReadRegistry(hive, path, name, out bool existed, out string? raw, out _);

        if (!existed || raw is null) return null;
        return int.TryParse(raw, out int value) ? value : null;
    }

    /// <summary>Puts a recorded value back, or removes the value if it did not exist before.</summary>
    private static bool RestoreRegistry(RegistryRecord record, out string error)
    {
        error = string.Empty;

        try
        {
            if (!Enum.TryParse<RegistryHive>(record.Hive, out var hive))
            {
                error = "unknown registry root";
                return false;
            }

            using var baseKey = RegistryKey.OpenBaseKey(hive, RegistryView.Default);

            if (!record.Existed)
            {
                using var key = baseKey.OpenSubKey(record.Path, writable: true);
                key?.DeleteValue(record.Name, throwOnMissingValue: false);
                return true;
            }

            using var writeKey = baseKey.CreateSubKey(record.Path, writable: true);
            if (writeKey is null)
            {
                error = "the registry key could not be opened for writing";
                return false;
            }

            var kind    = (RegistryValueKind)record.Kind;
            object value = kind == RegistryValueKind.DWord && int.TryParse(record.Value, out int dword)
                ? dword
                : record.Value;

            writeKey.SetValue(record.Name, value, kind);
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    private static bool CaptureEnabled()
        => ReadDword(RegistryHive.CurrentUser, @"System\GameConfigStore", "GameDVR_Enabled") == 1
           || ReadDword(RegistryHive.CurrentUser,
                        @"Software\Microsoft\Windows\CurrentVersion\GameDVR", "AppCaptureEnabled") == 1;

    // ═════════════════════════════════════════════════════════════════════════
    // Process helper
    // ═════════════════════════════════════════════════════════════════════════

    private static bool RunProcess(string fileName, string arguments, out string stdout, out string stderr)
    {
        stdout = string.Empty;
        stderr = string.Empty;

        try
        {
            var info = new ProcessStartInfo(fileName, arguments)
            {
                UseShellExecute        = false,
                CreateNoWindow         = true,
                RedirectStandardOutput = true,
                RedirectStandardError  = true,
            };

            using var process = Process.Start(info);
            if (process is null) return false;

            stdout = process.StandardOutput.ReadToEnd();
            stderr = process.StandardError.ReadToEnd();

            if (!process.WaitForExit(15000))
            {
                try { process.Kill(entireProcessTree: true); } catch { }
                stderr = "the command did not finish in time";
                return false;
            }

            return process.ExitCode == 0;
        }
        catch (Exception ex)
        {
            stderr = ex.Message;
            return false;
        }
    }

    // ═════════════════════════════════════════════════════════════════════════
    // Snapshot store
    // ═════════════════════════════════════════════════════════════════════════

    private sealed class RegistryRecord
    {
        public string Action  { get; set; } = string.Empty;
        public string Hive    { get; set; } = string.Empty;
        public string Path    { get; set; } = string.Empty;
        public string Name    { get; set; } = string.Empty;
        public bool   Existed { get; set; }
        public int    Kind    { get; set; }
        public string Value   { get; set; } = string.Empty;
    }

    private sealed class ServiceRecord
    {
        public string Action     { get; set; } = string.Empty;
        public string Name       { get; set; } = string.Empty;
        public int    StartType  { get; set; } = -1;
        public bool   WasRunning { get; set; }
    }

    private sealed class BoostSnapshot
    {
        public string AppliedAt          { get; set; } = string.Empty;
        public string Profile            { get; set; } = string.Empty;
        public List<string> Actions      { get; set; } = new();
        public string PowerPlanGuid      { get; set; } = string.Empty;
        public List<RegistryRecord> Registry { get; set; } = new();
        public List<ServiceRecord> Services  { get; set; } = new();
        public List<string> StartupItemIds   { get; set; } = new();
    }

    private BoostSnapshot LoadSnapshot(out bool corrupt)
    {
        corrupt = false;

        try
        {
            if (!File.Exists(SnapshotPath)) return new BoostSnapshot();

            lock (_gate)
            {
                string json = File.ReadAllText(SnapshotPath);
                var snapshot = JsonSerializer.Deserialize<BoostSnapshot>(json);
                if (snapshot is null)
                {
                    corrupt = true;
                    return new BoostSnapshot();
                }

                return snapshot;
            }
        }
        catch
        {
            // An unreadable snapshot must not block the UI; it is reported as
            // "nothing applied", and the file is left alone rather than deleted.
            corrupt = true;
            return new BoostSnapshot();
        }
    }

    private BoostSnapshot LoadSnapshot() => LoadSnapshot(out _);

    private void SaveSnapshot(BoostSnapshot snapshot)
    {
        try
        {
            lock (_gate)
            {
                Directory.CreateDirectory(_dataDir);

                if (File.Exists(SnapshotPath))
                {
                    try { File.Copy(SnapshotPath, SnapshotPath + ".bak", overwrite: true); }
                    catch { /* keep going: the backup copy is a convenience, not the record */ }
                }

                File.WriteAllText(SnapshotPath,
                    JsonSerializer.Serialize(snapshot, new JsonSerializerOptions { WriteIndented = true }));
            }
        }
        catch (Exception ex)
        {
            Log("SNAPSHOT", "save", "failed: " + ex.Message);
        }
    }

    private void DeleteSnapshot()
    {
        try
        {
            lock (_gate)
            {
                if (File.Exists(SnapshotPath)) File.Delete(SnapshotPath);
            }
        }
        catch (Exception ex)
        {
            Log("SNAPSHOT", "delete", "failed: " + ex.Message);
        }
    }

    // ═════════════════════════════════════════════════════════════════════════
    // Log
    // ═════════════════════════════════════════════════════════════════════════

    private void Log(string action, string subject, string details)
    {
        try
        {
            Directory.CreateDirectory(_dataDir);

            var line = new StringBuilder()
                .Append('[').Append(DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss zzz")).Append("] ")
                .Append('[').Append(action).Append("] ")
                .Append(subject).Append(" | ").Append(details)
                .Append(Environment.NewLine)
                .ToString();

            lock (_gate)
                File.AppendAllText(LogPath, line);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[GamingBoostService] log failed: {ex.Message}");
        }
    }
}
