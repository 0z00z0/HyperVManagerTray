namespace HyperVManagerTray.Models;

/// <summary>A VM power operation the user (or a rule) requested.</summary>
public enum VmOpKind { Start, Resume, Pause, Save, Shutdown }

/// <summary>
/// Where a <see cref="VmOpKind"/> request originated — recorded in vm-power.log (issue #20).
///
/// <para><see cref="Tray"/> has had NO producer since issue #34 removed every power verb from the tray
/// menu (the dashboard is one click away, is state-aware, and can report an outcome — a native Win32 menu
/// can do none of that). It is kept rather than deleted for two reasons: existing vm-power.log files are
/// full of <c>origin=Tray</c> lines that a reader will want to interpret, and the members are only ever
/// rendered BY NAME into a log — never persisted, serialised or matched by ordinal — so a dead member
/// costs nothing, while renumbering the live ones to drop it would buy nothing.</para>
///
/// <para><see cref="Mqtt"/> is a command from the broker (issue #75), gated through
/// <c>VmStateUi.AllowedVerbs</c> exactly as the dashboard's own buttons are.</para>
/// </summary>
public enum VmOpOrigin { Tray, Dashboard, Auto, Mqtt, Settings }

/// <summary>Lifecycle phase of a <see cref="VmOpKind"/>.</summary>
public enum VmOpPhase { Requested, Running, Succeeded, Failed }

/// <summary>
/// Progress of an in-flight VM power operation, surfaced from the WMI job so the dashboard can show
/// "Requesting start…" immediately, then live progress ("Saving (47%)…"), then success or the exact
/// failure text (e.g. "not enough memory").
/// </summary>
/// <param name="Percent">0–100 when the WMI job reports it; null otherwise.</param>
/// <param name="Message">
/// The short line for the dashboard card's state column (e.g. "Requesting start…", "Saving (47%)…",
/// "Not enough memory") — built by <see cref="Helpers.WmiVmMapper.ProgressMessage"/> and short enough
/// for that column, so the card never cuts it mid-word.
/// </param>
/// <param name="VmId">The VM ID the operation acts on — what every listener keys by.</param>
/// <param name="VmName">The VM's name, for balloons and logs only.</param>
/// <param name="Detail">
/// The sentence behind <paramref name="Message"/>: what was being done, what stopped it and what can be
/// done about it, built by <see cref="Helpers.VmFailureText"/>. Carried separately so the card's
/// tooltip, the balloon and the published entity all say the same thing while the card itself stays one
/// short line. Null for every phase but a failure.
/// </param>
public readonly record struct VmOperationProgress(
    string VmId, VmOpKind Kind, VmOpPhase Phase, int? Percent, string? Message, string VmName = "",
    string? Detail = null);
