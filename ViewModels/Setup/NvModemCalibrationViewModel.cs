using System;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using MissionPlanner.Services;
using Outcome = MissionPlanner.Services.Nv5CalibrationBankSession.Outcome;
using Target = MissionPlanner.Services.Nv5ConfigurationClient.Target;

namespace MissionPlanner.ViewModels.Setup;

/// <summary>One correction of the bank, as the calibration window lists it.</summary>
public sealed record NvCalibrationEntryRow(string Radio, string OtherEnd, string OtherEndTip,
    string Plane, string Evidence, string UseTip, string Offset, string BurstSigma,
    string PersistentSigma) {
  internal string Details { get; init; } = "";
}

/// <summary>
/// The calibration bank of one modem: read whole when the window opens, shown as the modem's own
/// record description and one row per correction, exported exactly as read, and replaced whole by
/// an imported bank or the empty bank. Every save goes through the modem's calibration
/// transaction, which restarts the modem with its radios stopped and reads the bank back.
/// </summary>
/// <remarks>
/// Calibration is optional: distance and LPS work with raw ranges. A save that has been committed
/// is followed to its outcome before the window closes; one stopped before its commit is aborted
/// on the modem first.
/// </remarks>
public sealed partial class NvModemCalibrationViewModel : ObservableObject {
  private const string FileFormat = "nv5-calibration-bank";

  private readonly Nv5CalibrationBankSession _session;
  private Target _modem;
  private Nv5CalibrationBankView? _view;
  /// <summary>Close was asked for while a save could not be left; close when settled.</summary>
  private bool _closeWhenSettled;
  /// <summary>Closing stopped a save before its commit; close once the modem has answered the
  /// abort.</summary>
  private bool _closeWhenStopped;

  /// <param name="modem">The modem whose bank the window shows.</param>
  /// <param name="modemName">How the window names the modem.</param>
  /// <param name="clock">Milliseconds on the page's clock.</param>
  /// <param name="system">MAVLink system id of this application's frames.</param>
  /// <param name="component">MAVLink component id of this application's frames.</param>
  internal NvModemCalibrationViewModel(Target modem, string modemName, Func<uint> clock,
      byte system, byte component) {
    _modem = modem;
    ModemName = modemName;
    _session = new Nv5CalibrationBankSession(clock, system, component);
    _session.SendFrame += (frame, target) => SendFrame?.Invoke(frame, target);
    _session.Changed += Refresh;
    _session.Finished += OnFinished;
    _session.ObserveTarget(modem, 0);
    ShowBank();
    Refresh();
  }

  /// <summary>A frame to send on the modem's own link.</summary>
  internal event Action<Nv5ConfigurationFrame, Target>? SendFrame;

  /// <summary>A close that waited for a save to settle or stop can go ahead.</summary>
  internal event Action? CloseRequested;

  /// <summary>Asks before a save; the window asks the operator, tests answer at once.</summary>
  internal Func<string, Task<bool>> Confirm { get; set; } = _ => Task.FromResult(false);

  internal Nv5CalibrationBankSession Session => _session;

  internal string ModemName { get; }

  public string Title => $"Ranging calibration · {ModemName}";

  public string Explanation =>
      "Calibration is optional: distance and LPS work with raw ranges. A correction saved here "
      + "applies only where the modem finds that it matches the radio, the other end, the radio "
      + "profile and the antenna assemblies; elsewhere the ranges stay raw.";

  /// <summary>An LPS rover saves only with a fresh, disarmed flight controller; refusals say
  /// so.</summary>
  internal bool LpsRover {
    get => _session.LpsRover;
    set => _session.LpsRover = value;
  }

  public ObservableCollection<NvCalibrationEntryRow> Entries { get; } = [];

  [ObservableProperty]
  private NvCalibrationEntryRow? _selectedEntry;

  [ObservableProperty]
  private string _bankState = "Bank: not read yet.";

  [ObservableProperty]
  private string _bankDetails = "";

  [ObservableProperty]
  private bool _bankDetailsProblem;

  [ObservableProperty]
  private string _entryDetails = "";

  [ObservableProperty]
  private bool _canRead;

  [ObservableProperty]
  private bool _canExport;

  [ObservableProperty]
  private bool _canImport;

  [ObservableProperty]
  private bool _canClear;

  /// <summary>Why the actions are greyed, next to them; empty when they are not.</summary>
  [ObservableProperty]
  private string _hint = "";

  /// <summary>Shown in red while the modem's radios are stopped for a save.</summary>
  [ObservableProperty]
  private string _radiosPaused = "";

  [ObservableProperty]
  private string _status = "";

  [ObservableProperty]
  private bool _statusProblem;

  /// <summary>The window stays open while the modem saves and restarts.</summary>
  [ObservableProperty]
  private bool _canClose = true;

  public bool HasHint => Hint.Length != 0;

  public bool HasRadiosPaused => RadiosPaused.Length != 0;

  public string? CloseTip => CanClose ? null
      : "The window stays open while the modem saves and restarts.";

  partial void OnHintChanged(string value) => OnPropertyChanged(nameof(HasHint));

  partial void OnRadiosPausedChanged(string value) => OnPropertyChanged(nameof(HasRadiosPaused));

  partial void OnCanCloseChanged(bool value) => OnPropertyChanged(nameof(CloseTip));

  partial void OnSelectedEntryChanged(NvCalibrationEntryRow? value) =>
      EntryDetails = value?.Details ?? "";

  /// <summary>Follows the modem's route and boot; another modem is ignored.</summary>
  internal void Observe(Target target, uint uptimeMs) {
    if (!target.Uid.AsSpan().SequenceEqual(_modem.Uid)) {
      return;
    }
    _modem = target;
    _session.ObserveTarget(target, uptimeMs);
  }

  internal void Receive(MAVLink.MAVLinkMessage message, object route) =>
      _session.Receive(message, route);

  internal void Service() => _session.Service();

  /// <summary>Reads the whole bank from the modem; reading never touches its radios.</summary>
  internal void ReadBank() {
    if (_session.Busy) {
      return;
    }
    bool started = _session.Read();
    Refresh();
    if (!started) {
      SetStatus(_session.Status, true);
    }
  }

  /// <summary>Writes the bank exactly as read, with the modem's digest, to a file that holds the
  /// device record only.</summary>
  internal bool ExportBank(string path) {
    if (_session.Current is not { Valid: true } snapshot || _session.Busy) {
      SetStatus("Read the bank before exporting it.", true);
      return false;
    }
    var document = new JsonObject {
      ["format"] = FileFormat,
      ["version"] = 1,
      ["contents"] = "device record only; no measurements or host check report",
      ["modem"] = new JsonObject {
        ["name"] = ModemName,
        ["uid"] = Hex(snapshot.Uid),
      },
      ["read"] = new JsonObject {
        ["scope"] = "committed",
        ["resource_revision"] = snapshot.Revision.ToString(CultureInfo.InvariantCulture),
        ["boot_nonce"] = snapshot.BootNonce.ToString(CultureInfo.InvariantCulture),
        ["digest"] = Hex(snapshot.Digest),
        ["running"] = snapshot.Active,
      },
      ["bank"] = new JsonObject {
        ["envelope"] = snapshot.Envelope,
        ["payload"] = snapshot.Payload,
        ["generation"] = snapshot.Generation,
        ["revision"] = snapshot.BankRevision.ToString(CultureInfo.InvariantCulture),
        ["entries"] = snapshot.Entries,
      },
      ["record"] = Hex(snapshot.Record),
      ["exported_utc"] = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ",
          CultureInfo.InvariantCulture),
    };
    byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(document,
        new JsonSerializerOptions { WriteIndented = true });
    if (!WriteFile(path, bytes)) {
      SetStatus($"Could not write {path}.", true);
      return false;
    }
    SetStatus($"Exported the bank as read to {path}.");
    return true;
  }

  /// <summary>
  /// Replaces the whole bank with one from an exported file or a bare 2048-byte record, after the
  /// modem's own admission check and the operator's confirmation, sealed as the next bank of this
  /// modem.
  /// </summary>
  internal async Task<bool> ImportBank(string path) {
    string problem = _session.Busy ? "Wait until the modem has finished." : "";
    uint generation = 0;
    ulong revision = 0;
    if (problem.Length == 0) {
      NextCounters(out generation, out revision, out problem);
    }
    byte[] record = [];
    string fileUid = "";
    if (problem.Length == 0) {
      problem = ReadBankFile(path, out record, out fileUid);
    }
    Nv5CalibrationBankView? view = null;
    if (problem.Length == 0) {
      view = Nv5CalibrationBank.Inspect(record, _modem.Uid);
      // The modem's own admission check, the one it runs before it saves or loads.
      string refusal = Nv5CalibrationBank.Refusal(record, _modem.Uid);
      if (view.Status == Nv5CalibrationBankView.Kind.UnsupportedPayload) {
        problem = "The file's bank has a version this firmware does not read, so the modem would "
            + "refuse it.";
      } else if (refusal.Length != 0) {
        string named = fileUid.Length == 0 || view.BelongsToDevice ? ""
            : $" (the file names UID {fileUid})";
        problem = $"The modem would refuse the file's bank: {refusal}{named}.";
      }
    }
    byte[] sealedRecord = [];
    if (problem.Length == 0) {
      (sealedRecord, problem) = Nv5CalibrationBank.Rebase(record, generation, revision);
    }
    if (problem.Length != 0) {
      SetStatus(problem, true);
      return false;
    }
    string question = $"Replace the whole calibration bank of {ModemName} with the file's bank of "
        + $"{Corrections(view!.Bank?.Entries.Count ?? 0)} ({path})?{Environment.NewLine}"
        + Environment.NewLine + "Saving stops the modem's radios, writes the bank, restarts the "
        + "modem and reads the bank back. Its data link is down meanwhile.";
    if (!await Confirm(question) || !_session.Save(sealedRecord)) {
      Refresh();
      SetStatus("Nothing was imported.");
      return false;
    }
    Refresh();
    return true;
  }

  /// <summary>Saves the empty bank after the operator's confirmation; distance and LPS go on with
  /// raw ranges.</summary>
  internal async Task<bool> ClearBank() {
    string problem = _session.Busy ? "Wait until the modem has finished." : "";
    uint generation = 0;
    ulong revision = 0;
    if (problem.Length == 0) {
      NextCounters(out generation, out revision, out problem);
    }
    if (problem.Length != 0) {
      SetStatus(problem, true);
      return false;
    }
    byte[] empty = Nv5CalibrationBank.EncodeEmpty(generation, revision);
    string question = $"Clear the calibration bank of {ModemName}? Its "
        + $"{Corrections((int)(_session.Current?.Entries ?? 0))} are gone for good unless "
        + "exported; distance and LPS go on with raw ranges." + Environment.NewLine
        + Environment.NewLine + "Saving stops the modem's radios, writes the empty bank, "
        + "restarts the modem and reads the bank back. Its data link is down meanwhile.";
    if (!await Confirm(question) || !_session.Save(empty)) {
      Refresh();
      SetStatus("Nothing was cleared.");
      return false;
    }
    Refresh();
    return true;
  }

  /// <summary>
  /// Closes unless a sent commit is still settling, which closes the window by itself once the
  /// bank reads back as saved. A read ends at once; a save stopped before its commit is aborted on
  /// the modem first, and <see cref="CloseRequested"/> follows once the modem has answered.
  /// </summary>
  internal bool TryClose() {
    // A sent commit is followed to its end: closing now would hide whether it took effect.
    if (_session.Settling) {
      _closeWhenSettled = true;
      SetStatus("The modem is saving. This window closes once its bank has been read back and "
          + "holds the new bank; otherwise it stays open with the outcome.");
      return false;
    }
    // Already stopping a save for this close: the window goes once the modem has answered.
    if (_closeWhenStopped) {
      return false;
    }
    _session.Cancel();
    // A save stopped before its commit is being aborted on the modem. Waiting for that frees the
    // modem's writer at once, instead of when its lease runs out.
    if (_session.Busy) {
      _closeWhenStopped = true;
      Refresh();
      SetStatus("Stopping the save. This window closes once the modem has released it.");
      return false;
    }
    return true;
  }

  private void OnFinished(Outcome outcome) {
    ShowBank();
    Refresh();
    if (_closeWhenStopped && !_session.Busy) {
      // Closing stopped this save before its commit, and the modem has been told.
      _closeWhenStopped = false;
      CloseRequested?.Invoke();
      return;
    }
    if (!_closeWhenSettled || _session.Busy) {
      return;
    }
    // Only a confirmed save closes the window by itself; anything else stays in view.
    _closeWhenSettled = false;
    if (outcome == Outcome.Saved) {
      CloseRequested?.Invoke();
      return;
    }
    SetStatus($"The window stayed open: {_session.Status}", outcome != Outcome.Held);
  }

  private void SetStatus(string text, bool problem = false) {
    Status = text;
    StatusProblem = problem;
  }

  /// <summary>The modem accepts only the next generation and revision of the bank it holds, as
  /// it reported them itself.</summary>
  private void NextCounters(out uint generation, out ulong revision, out string problem) {
    generation = 0;
    revision = 0;
    problem = "";
    if (_session.Current is not { Valid: true } snapshot) {
      problem = "Read the modem's bank first: a save replaces it whole.";
      return;
    }
    if (snapshot.Generation == uint.MaxValue || snapshot.BankRevision == ulong.MaxValue) {
      problem = "The bank's generation or revision cannot advance any further.";
      return;
    }
    generation = snapshot.Generation + 1;
    revision = snapshot.BankRevision + 1;
  }

  /// <summary>An exported bank file, checked against its own digest, or a bare record; the
  /// problem in operator words otherwise.</summary>
  private static string ReadBankFile(string path, out byte[] record, out string fileUid) {
    record = [];
    fileUid = "";
    byte[] bytes;
    try {
      using FileStream stream = File.OpenRead(path);
      bytes = new byte[Math.Min(stream.Length, 1 << 20)];
      stream.ReadExactly(bytes);
    } catch (Exception exception) when (exception is IOException
        or UnauthorizedAccessException) {
      return $"Could not read {path}.";
    }
    if (bytes.Length == Nv5CalibrationBank.RecordBytes && bytes[0] != (byte)'{') {
      record = bytes;
      return "";
    }
    try {
      JsonObject? document = JsonNode.Parse(bytes)?.AsObject();
      if (document == null || (string?)document["format"] != FileFormat
          || document["version"]?.GetValue<int>() != 1) {
        return $"{path} is not a calibration bank file.";
      }
      record = Convert.FromHexString((string?)document["record"] ?? "");
      fileUid = (string?)document["modem"]?["uid"] ?? "";
      string digest = (string?)document["read"]?["digest"] ?? "";
      if (record.Length != Nv5CalibrationBank.RecordBytes
          || !string.Equals(digest, Hex(Nv5CalibrationBank.ResourceDigest(record)),
              StringComparison.OrdinalIgnoreCase)) {
        record = [];
        return $"{path} is damaged: its record does not match its digest.";
      }
      return "";
    } catch (Exception exception) when (exception is JsonException or FormatException
        or InvalidOperationException) {
      record = [];
      return $"{path} is not a calibration bank file.";
    }
  }

  /// <summary>Writes a new, unpredictably named file beside the destination and moves it into
  /// place once complete; a failure removes that file and touches no other.</summary>
  private static bool WriteFile(string path, byte[] bytes) {
    string fullPath;
    try {
      fullPath = Path.GetFullPath(path);
    } catch (Exception exception) when (exception is ArgumentException
        or NotSupportedException or PathTooLongException) {
      return false;
    }
    string temporary = Path.Combine(Path.GetDirectoryName(fullPath) ?? ".",
        $".calibration-{Convert.ToHexString(RandomNumberGenerator.GetBytes(8)).ToLowerInvariant()}"
            + ".tmp");
    bool created = false;
    try {
      using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write,
          FileShare.None)) {
        created = true;
        stream.Write(bytes);
        stream.Flush(flushToDisk: true);
      }
      File.Move(temporary, fullPath, overwrite: true);
      return true;
    } catch (Exception exception) when (exception is IOException
        or UnauthorizedAccessException) {
      if (created) {
        try {
          File.Delete(temporary);
        } catch (Exception cleanup) when (cleanup is IOException
            or UnauthorizedAccessException) {
          // The partial file is left where it is; the status names the failure.
        }
      }
      return false;
    }
  }

  private void ShowBank() {
    Entries.Clear();
    SelectedEntry = null;
    EntryDetails = "";
    _view = null;
    if (_session.Current is not { Valid: true } snapshot) {
      BankState = _session.Busy ? "Bank: reading…" : "Bank: not read yet.";
      BankDetails = "";
      BankDetailsProblem = false;
      return;
    }
    string running = snapshot.Active ? "the modem runs it"
        : "the modem runs an earlier bank until it restarts";
    BankState = snapshot.Entries == 0
        ? $"Bank: no calibration, so ranges are raw; revision {snapshot.BankRevision}, {running}."
        : $"Bank: {Corrections((int)snapshot.Entries)} stored, revision {snapshot.BankRevision}, "
            + $"generation {snapshot.Generation}; {running}.";
    string details = $"Envelope {snapshot.Envelope}, payload {snapshot.Payload}, digest "
        + $"{Hex(snapshot.Digest.AsSpan(0, 8).ToArray())}.";
    _view = Nv5CalibrationBank.Inspect(snapshot.Record, snapshot.Uid);
    bool problem = false;
    if (_view.Status == Nv5CalibrationBankView.Kind.Invalid) {
      details += $" The stored bank is not valid: {_view.Problem}. The modem does not use it; "
          + "ranges stay raw.";
      problem = true;
    } else if (_view.Status == Nv5CalibrationBankView.Kind.UnsupportedPayload) {
      details += $" The stored bank has a version this application cannot read ({_view.Problem})."
          + " It stays exportable; the modem uses it only if its firmware reads it.";
    } else if (snapshot.Entries != 0) {
      string refusal = Nv5CalibrationBank.Refusal(snapshot.Record, snapshot.Uid);
      if (refusal.Length != 0) {
        details += $" The modem refuses this whole bank: {refusal}. None of it applies; ranges "
            + "stay raw.";
        problem = true;
      }
    }
    BankDetails = details;
    BankDetailsProblem = problem;
    if (_view.Bank is not { } bank) {
      return;
    }
    foreach (Nv5BankEntry entry in bank.Entries) {
      Entries.Add(Row(bank, entry));
    }
    SelectedEntry = Entries.Count != 0 ? Entries[0] : null;
  }

  private static NvCalibrationEntryRow Row(Nv5CalibrationBank bank, Nv5BankEntry entry) {
    Nv5BankProfile profile = bank.Profiles[entry.Profile];
    Nv5BankRadio radio = bank.Radios[profile.Radio];
    bool wholeAssembly = entry.Scope == (byte)Nv5CalibrationScope.WholeAssembly;
    bool usable = entry.Checked && entry.Evidence != (byte)Nv5CalibrationEvidence.Synthetic;
    string use = !usable ? "Not used: the modem refuses unchecked and synthetic corrections."
        : wholeAssembly && entry.Evidence == (byte)Nv5CalibrationEvidence.Radiated
            ? "LPS and distance readouts can use it, where it matches."
            : "Distance readouts only; LPS does not use it.";
    string evidence = entry.Evidence switch {
      (byte)Nv5CalibrationEvidence.Conducted => "Conducted",
      (byte)Nv5CalibrationEvidence.Radiated => "Radiated",
      _ => "Synthetic",
    };
    string policy = profile.PersistentPolicy switch {
      (byte)Nv5PersistentPolicy.IndependentAdditional =>
          "added once to the field's surveyed beacon bias",
      (byte)Nv5PersistentPolicy.JointEnvelopeAdditional =>
          $"added as a joint envelope for {profile.MaximumGroup} related beacons",
      _ => "covered by the field's surveyed beacon bias",
    };
    string details = $"Holds for: {Number(entry.MinimumMetres, "F2")} to "
        + $"{Number(entry.MaximumMetres, "F2")} m, RSSI {entry.MinimumRssiDbm} to "
        + $"{entry.MaximumRssiDbm} dBm, bursts up to "
        + $"{Number(entry.MaximumSpanMicros / 1e6, "F3")} s. Profile: SF{profile.SpreadingFactor}, "
        + $"{profile.BandwidthHz / 1000} kHz, {(profile.Extended ? "extended" : "normal")} mode, "
        + $"{Count(profile.Exchanges, "exchange")}, {profile.PowerDbm} dBm, "
        + $"{Count(profile.Exchanges, "carrier")}; persistent part {policy}.";
    if (wholeAssembly) {
      details += $" Antenna assemblies: this radio {Hex(radio.Assembly)}, other end "
          + $"{Hex(entry.PeerAssembly)}.";
    }
    details += $" Calibration ID: {Hex(entry.CalibrationId)}.";
    return new NvCalibrationEntryRow(
        $"Radio {radio.Channel} · {(profile.Manager ? "measures" : "answers")}",
        $"UID {ShortHex(entry.PeerUid)} · Radio {entry.PeerChannel} · "
            + (entry.PeerManager ? "measures" : "answers"),
        $"MCU UID {Hex(entry.PeerUid)}, path {entry.PeerPathText}.",
        wholeAssembly ? "Whole assembly" : "RF connectors",
        $"{evidence} · {(entry.Checked ? "checked" : "not checked")}",
        use,
        Number(entry.OffsetMetres, "F4"),
        Sigma(entry.IndependentVariance),
        Sigma(entry.PersistentVariance)) { Details = details };
  }

  private void Refresh() {
    Nv5CalibrationBankSession.Snapshot? snapshot = _session.Current;
    string blocked = _session.Busy
        ? (_session.Saving ? "The modem is saving." : "The modem is being read.")
        : snapshot is not { Valid: true } ? "Available once the bank has been read." : "";
    CanRead = !_session.Busy;
    CanExport = blocked.Length == 0;
    CanImport = blocked.Length == 0;
    CanClear = blocked.Length == 0;
    Hint = blocked;
    if (snapshot is not { Valid: true }) {
      BankState = _session.Busy ? "Bank: reading…" : "Bank: not read yet.";
    }
    if (_session.Busy || _session.LastOutcome != Outcome.None) {
      string progress = _session.Progress;
      SetStatus(progress.Length == 0 ? _session.Status : $"{_session.Status} ({progress})",
          !_session.Busy && _session.LastOutcome is Outcome.Unknown or Outcome.ReadFailed
              or Outcome.NotSaved);
    }
    RadiosPaused = _session.RadiosPaused
        ? $"{ModemName} has stopped its radios to save calibration and restarts; its data link is "
            + "down until it is back."
        : "";
    CanClose = !_session.RadiosPaused;
  }

  private static string Corrections(int count) =>
      count == 1 ? "1 correction" : $"{count} corrections";

  private static string Count(int count, string noun) =>
      count == 1 ? $"1 {noun}" : $"{count} {noun}s";

  private static string Number(double value, string format) =>
      value.ToString(format, CultureInfo.InvariantCulture);

  /// <summary>A variance as the standard deviation an operator reads, with the stored square
  /// beside it.</summary>
  private static string Sigma(double variance) =>
      !double.IsFinite(variance) || variance < 0 ? "invalid"
      : $"{Number(Math.Sqrt(variance), "F3")} m ({variance.ToString("g6",
          CultureInfo.InvariantCulture)} m²)";

  private static string Hex(byte[] bytes) => Convert.ToHexString(bytes).ToLowerInvariant();

  /// <summary>A long identity, short enough for a table cell; the tip has it whole.</summary>
  private static string ShortHex(byte[] bytes) {
    string full = Hex(bytes);
    return full.Length > 14 ? $"{full[..8]}…{full[^4..]}" : full;
  }
}
