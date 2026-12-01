using System;
using System.Linq;
using System.Security.Cryptography;
using Phase = MissionPlanner.Services.Nv5ConfigurationClient.ClientPhase;
using Target = MissionPlanner.Services.Nv5ConfigurationClient.Target;

namespace MissionPlanner.Services;

/// <summary>
/// The calibration bank of one modem, read and replaced as a whole through the separate NV5_CAL_*
/// resource. Every read is one immutable snapshot whose 2048 bytes are checked against the modem's
/// own digest; every save stages LENGTH and all 512 words, commits only the digest the modem
/// validated, and ends with the modem's restart and a full read back.
/// </summary>
/// <remarks>
/// The session has no timers or threads. Its owner calls <see cref="Service"/> regularly, sends
/// every frame of <see cref="SendFrame"/> on the target's link, and delivers that link's replies to
/// <see cref="Receive"/>, which sends the next request at once. A commit's outcome is attributed to
/// this save only by its own durable receipt; a matching read back without one is
/// <see cref="Outcome.Held"/>, never <see cref="Outcome.Saved"/>.
/// </remarks>
internal sealed class Nv5CalibrationBankSession {
  internal const int RecordBytes = Nv5CalibrationBank.RecordBytes;

  /// <summary>One coherent read of the bank, exactly as the modem served it.</summary>
  internal sealed record Snapshot(byte[] Uid, byte[] Digest, byte[] Record, ulong BootNonce,
      ulong Revision, uint Envelope, uint Payload, uint Generation, uint Entries,
      ulong BankRevision, bool Active) {
    internal bool Valid => Record.Length == RecordBytes && Digest.Length == 32;
  }

  internal enum Outcome {
    None,
    Read,
    ReadFailed,
    /// <summary>This save's durable receipt arrived and the bank read back is byte for byte the
    /// same.</summary>
    Saved,
    /// <summary>The bank read back is byte for byte what was sent, but this save's own receipt
    /// was lost: the modem holds what was asked for, without proof that this save wrote
    /// it.</summary>
    Held,
    /// <summary>The modem refused before anything was written, or restarted still holding the old
    /// bank.</summary>
    NotSaved,
    /// <summary>A commit was sent but neither its receipt nor a read back settled the
    /// result.</summary>
    Unknown,
  }

  private enum Step {
    Idle,
    Info,
    ReadBegin,
    Read,
    ReadEnd,
    /// <summary>A busy reader: wait, then ask again.</summary>
    Wait,
    Begin,
    Stage,
    Validate,
    Commit,
    Restart,
    Recover,
    /// <summary>A save stopped before its commit: the request in flight settles, then
    /// ABORT.</summary>
    Aborting,
  }

  private const ushort Words = 512;
  private const uint QuietLimitMs = 12000;
  private const uint RestartLimitMs = 60000;
  private const uint RecoverLimitMs = 30000;
  /// <summary>While the restart after a commit is awaited, the modem is asked this often which
  /// boot runs.</summary>
  private const uint ProbeMs = 1000;
  /// <summary>However the modem restarts, a commit's outcome is settled, or called unknown, by
  /// then.</summary>
  private const uint SettleLimitMs = 180000;
  /// <summary>A busy reader is asked again this often, for longer than the modem's 10 s read
  /// lease.</summary>
  private const uint BusyRetryMs = 1000;
  private const byte BusyRetries = 12;
  private static readonly string[] Metadata =
      ["ENVELOPE", "PAYLOAD", "GENERATION", "REV_LO", "REV_HI", "ENTRIES"];

  private readonly Func<uint> _clock;
  private readonly Nv5ConfigurationClient _client;
  private Target? _target;
  private Snapshot? _snapshot;
  private byte[] _partial = [];
  private readonly uint[] _partialWords = new uint[Metadata.Length];
  private Nv5ConfigResultMessage _partialResult;
  private bool _partialActive;
  private byte[] _record = [];
  private byte[] _expected = [];
  private Step _step = Step.Idle;
  private Outcome _outcome = Outcome.None;
  private string _status = "";
  private string _abortText = "";
  private ulong _expectedRevision;
  private ulong _baseRevision;
  private ulong _commitBoot;
  private uint _progressAt;
  private uint _uptime;
  private uint _retryAt;
  private uint _commitAt;
  private uint _probeAt;
  private ushort _index;
  private byte _refusal;
  private byte _retries;
  private bool _reading;
  private bool _commitSent;
  private bool _readback;
  private bool _radiosDown;
  private bool _abortSent;
  private bool _recoveryAnswered;
  private bool _durable;
  private bool _durableKnown;
  private bool _notActive;

  /// <param name="clock">Milliseconds on the owner's clock.</param>
  /// <param name="system">MAVLink system id this session's frames carry, which replies
  /// target.</param>
  /// <param name="component">MAVLink component id this session's frames carry.</param>
  internal Nv5CalibrationBankSession(Func<uint> clock, byte system = 255, byte component = 190) {
    _clock = clock;
    _client = new Nv5ConfigurationClient(system, component,
        Nv5ConfigurationClient.ResourceKind.Calibration);
  }

  /// <summary>A frame to send on the target's own link.</summary>
  internal event Action<Nv5ConfigurationFrame, Target>? SendFrame;

  /// <summary>Status, progress or snapshot changed.</summary>
  internal event Action? Changed;

  internal event Action<Outcome>? Finished;

  /// <summary>An LPS rover saves only with a fresh, disarmed flight controller; its refusals say
  /// so.</summary>
  internal bool LpsRover { get; set; }

  internal bool Busy => _step != Step.Idle;

  /// <summary>From the commit until the modem answers again after restarting, its radios are
  /// stopped.</summary>
  internal bool RadiosPaused => _radiosDown && Busy;

  /// <summary>A commit was sent and its outcome is still being settled, read back
  /// included.</summary>
  internal bool Settling => _commitSent && Busy;

  internal bool Saving => Busy && (!_reading || _readback);

  internal Outcome LastOutcome => _outcome;

  /// <summary>What is happening or what happened, in operator words.</summary>
  internal string Status => _status;

  /// <summary>The modem's result code of the last refusal, or zero.</summary>
  internal byte Refusal => _refusal;

  internal Snapshot? Current => _snapshot;

  internal Target? Target => _target;

  /// <summary>Read progress as "read N of 519", or what was sent of a save; empty
  /// otherwise.</summary>
  internal string Progress => _step switch {
    Step.Read => $"read {_index} of {Nv5ConfigurationClient.CalibrationEntries}",
    Step.Stage => $"sent {_index} of {Words + 1}",
    _ => "",
  };

  /// <summary>SHA-256 over "NV5.CALBANK\0\x01" and the exact record: the modem's resource
  /// digest.</summary>
  internal static byte[] ResourceDigest(byte[] record) =>
      record.Length == RecordBytes ? Nv5CalibrationBank.ResourceDigest(record) : [];

  /// <summary>
  /// Follows the modem as the page sees it: a fall in uptime or a new route is a restart. After a
  /// commit, the boot nonce INFO reports shows a restart the uptime does not.
  /// </summary>
  internal void ObserveTarget(Target target, uint uptimeMs) {
    if (!target.Verified || target.Uid.Length != 18 || target.Route == null) {
      return;
    }
    bool sameUid = _target != null && target.Uid.AsSpan().SequenceEqual(_target.Uid);
    bool restart = sameUid && unchecked((int)(uptimeMs - _uptime)) < -100;
    bool moved = sameUid && (!Equals(target.Route, _target!.Route)
        || target.System != _target.System || target.Component != _target.Component
        || target.TransportEpoch != _target.TransportEpoch);
    _uptime = uptimeMs;
    if (!sameUid) {
      // A session belongs to one modem; another one starts it from nothing.
      if (Busy && !_commitSent) {
        Cancel();
      }
      _target = target;
      _snapshot = null;
      return;
    }
    Target previous = _target!;
    _target = target;
    if ((!restart && !moved) || !Busy) {
      return;
    }
    if (_commitSent && !_readback) {
      Restarted(target);
      return;
    }
    if (_reading) {
      // A read of the old boot or route is worthless: it is ended there and starts again here. A
      // read back keeps what the commit's receipt said.
      Nv5ConfigurationFrame? end = _client.AbandonRead(Now());
      if (end != null) {
        SendFrame?.Invoke(end, previous);
      }
      _step = Step.Idle;
      if (!Start(true)) {
        Finish(_readback ? Outcome.Unknown : Outcome.ReadFailed, _status);
      }
      return;
    }
    Finish(Outcome.NotSaved, "The modem restarted or changed its route before the save was "
        + "committed. Nothing was saved.");
  }

  /// <summary>Takes a reply of the modem; false when it is not this session's.</summary>
  internal bool Receive(MAVLink.MAVLinkMessage message, object route) {
    if (!Busy || _target == null
        || !_client.Receive(message, route, _target.TransportEpoch, Now())) {
      return false;
    }
    // Awaiting the restart, an answer from the boot that committed is no progress towards it.
    if (_step != Step.Restart) {
      _progressAt = Now();
    }
    if (_step == Step.Recover && message.msgid == NvModemMessageIds.Nv5CalResult) {
      // Only replies after Recover() reach here: its STATUS settles the commit, and a failed INFO
      // means the modem cannot say, so its bank is read either way.
      Nv5CalResultMessage reply = message.ToStructure<Nv5CalResultMessage>();
      _recoveryAnswered = reply.Operation == Nv5ConfigOperations.Status
          || (reply.Operation == Nv5ConfigOperations.Info && reply.Result != Nv5ConfigResults.Ok);
    }
    if (_step == Step.Read) {
      TakeValue();
    }
    if (Busy && !_client.Pending) {
      Advance();
    }
    if (Busy) {
      Pump();
    }
    return true;
  }

  /// <summary>Reads the committed bank; the last snapshot stays until this read
  /// completes.</summary>
  internal bool Read() {
    if (Busy) {
      return false;
    }
    _commitSent = _readback = _radiosDown = _durable = _durableKnown = _notActive = false;
    _retries = 0;
    _outcome = Outcome.None;
    _status = "Reading the calibration bank…";
    return Start(true);
  }

  /// <summary>
  /// Replaces the bank with exactly these bytes, which carry the next generation and revision of
  /// the bank last read; the save is based on that read, so a bank changed since is not
  /// overwritten.
  /// </summary>
  internal bool Save(byte[] record) {
    if (Busy || record.Length != RecordBytes || _snapshot is not { Valid: true } snapshot) {
      return false;
    }
    _record = (byte[])record.Clone();
    _expected = ResourceDigest(record);
    _expectedRevision = snapshot.Revision;
    _commitSent = _readback = _radiosDown = _durable = _durableKnown = _notActive = false;
    _abortSent = false;
    _retries = 0;
    _outcome = Outcome.None;
    _status = "Checking the modem before saving…";
    return Start(false);
  }

  /// <summary>
  /// Stops: a read ends its session, a save not yet committed is aborted on the modem, and a read
  /// back after a commit stops with the outcome unknown. A commit in flight cannot be withdrawn.
  /// </summary>
  internal void Cancel() {
    if (!Busy || _step == Step.Aborting) {
      return;
    }
    // A commit in flight, or the restart after it, cannot be withdrawn; its read back can.
    if (_commitSent && !_readback) {
      return;
    }
    if (_reading) {
      EndRead();
      Finish(_readback ? Outcome.Unknown : Outcome.None, _readback
          ? "Reading back was stopped: whether the save took effect is unknown. Read the bank "
              + "again."
          : "Reading was stopped.");
      return;
    }
    BeginAbort("Saving was stopped before the commit. Nothing was saved.");
  }

  /// <summary>Retries, timeouts and the next step; the owner calls this regularly.</summary>
  internal void Service() {
    if (!Busy) {
      return;
    }
    Pump();
    uint at = Now();
    uint quiet = unchecked(at - _progressAt);
    if (_commitSent && unchecked(at - _commitAt) > SettleLimitMs) {
      if (_reading) {
        EndRead();
      }
      Finish(Outcome.Unknown, "The modem did not settle within three minutes of the commit: "
          + "whether the bank was saved is unknown. Read the bank once the modem is steady.");
      return;
    }
    switch (_step) {
      case Step.Wait:
        if (unchecked(at - _retryAt) < 0x80000000u) {
          _step = Step.Idle;
          if (!Start(true)) {
            Finish(_readback ? Outcome.Unknown : Outcome.ReadFailed, _status);
          }
        }
        return;
      case Step.Restart:
        if (quiet > RestartLimitMs) {
          Finish(Outcome.Unknown, _notActive
              ? "The modem confirmed the save and was to restart by itself to load the bank, but "
                  + "it has not been seen restarting. Read the bank once it answers; restart the "
                  + "modem if it does not run the new bank."
              : _client.DurableConfirmed
                  ? "The modem confirmed the save, but it has not been seen restarting to load "
                      + "the bank. Read the bank once the modem answers; restart it if it does "
                      + "not run the new bank."
                  : "The save was sent but the modem neither confirmed it nor restarted: the "
                      + "outcome is unknown. Read the bank once the modem answers.");
          return;
        }
        // Whatever uptime was last seen, the boot nonce INFO reports shows the restart.
        if (!_client.Pending && unchecked(at - _probeAt) >= ProbeMs && _client.Probe(at)) {
          _probeAt = at;
          Pump();
        }
        return;
      case Step.Recover:
        // Ask what is there, whatever the receipt says; never repeat the commit.
        if (quiet > RecoverLimitMs) {
          BeginReadback();
        } else if (!_client.Pending) {
          Advance();
        }
        return;
      case Step.Aborting:
        if (quiet > QuietLimitMs) {
          Finish(Outcome.NotSaved, _abortText);
        } else if (!_client.Pending) {
          Advance();
        }
        return;
    }
    if (quiet > QuietLimitMs) {
      if (_commitSent && !_readback) {
        AwaitRestart("No answer to the commit. Waiting for the modem to restart…");
        return;
      }
      Fail(_reading ? "The modem stopped answering while it was read."
          : "The modem stopped answering.");
      return;
    }
    if (!_client.Pending) {
      Advance();
    }
  }

  private uint Now() => _clock();

  private static ulong FreshNonce() {
    ulong nonce = 0;
    while (nonce == 0) {
      nonce = BitConverter.ToUInt64(RandomNumberGenerator.GetBytes(8));
    }
    return nonce;
  }

  private static string ExpectedName(int index) =>
      index == 0 ? "LENGTH"
      : index <= Words ? $"W{index - 1:D3}"
      : Metadata[index - Words - 1];

  private void SetStatus(string text) {
    _status = text;
    Changed?.Invoke();
  }

  private bool Start(bool reading) {
    if (Busy || _target is not { Verified: true } target) {
      return false;
    }
    // The correlation of earlier requests carries on, so their late replies match nothing new.
    _client.Reset();
    _reading = reading;
    _refusal = 0;
    _index = 0;
    _progressAt = Now();
    if (!_client.Discover(target, Now())) {
      _step = Step.Idle;
      string route = Nv5ConfigurationClient.CalibrationRouteProblem(target);
      SetStatus(route.Length != 0 ? route
          : "This modem does not offer calibration transactions.");
      return false;
    }
    _step = Step.Info;
    Pump();
    Changed?.Invoke();
    return true;
  }

  private void Pump() {
    _client.Service(Now());
    if (_client.TakeOutbound(Now()) is { } frame && _target != null) {
      SendFrame?.Invoke(frame, _target);
    }
  }

  private void EndRead() {
    if (_client.AbandonRead(Now()) is { } frame && _target != null) {
      SendFrame?.Invoke(frame, _target);
    }
  }

  /// <summary>The restart that follows a commit: the modem answers again. Ask what became of the
  /// commit, never commit again.</summary>
  private void Restarted(Target target) {
    _radiosDown = false;
    if (_step != Step.Recover) {
      _step = Step.Recover;
      _progressAt = Now();
      SetStatus("The modem restarted. Asking it what it saved…");
    }
    _recoveryAnswered = false;
    if (!_client.Recover(target, Now())) {
      BeginReadback();
    } else {
      Pump();
    }
  }

  /// <summary>Waits for the restart that follows a commit, asking the modem meanwhile which boot
  /// runs.</summary>
  private void AwaitRestart(string text) {
    _step = Step.Restart;
    _progressAt = _probeAt = Now();
    SetStatus(text);
  }

  /// <summary>The request in flight settles first; then ABORT frees the modem's shared writer at
  /// once, rather than when its lease runs out.</summary>
  private void BeginAbort(string text) {
    _abortText = text;
    _abortSent = false;
    _step = Step.Aborting;
    _progressAt = Now();
    SetStatus("Stopping the save…");
    if (!_client.Pending) {
      Advance();
    }
  }

  private void BeginReadback() {
    if (!_durableKnown) {
      // Decided once, by the client that committed: its receipt, not what the modem runs.
      _durable = _client.DurableConfirmed;
      _durableKnown = true;
    }
    _readback = true;
    _step = Step.Idle;
    SetStatus("Reading back what the modem holds now…");
    if (!Start(true)) {
      Finish(Outcome.Unknown, "The bank could not be read back: the outcome is unknown.");
    }
  }

  private string RefusalText(byte result) => result switch {
    Nv5ConfigResults.Busy when _reading => "The modem's read session is in use.",
    // The modem answers BUSY for every reason it will not take a writer, not only another save.
    Nv5ConfigResults.Busy when LpsRover => "The modem cannot start a save now. An LPS rover saves "
        + "only while its flight controller is connected, identified and disarmed, with a fresh "
        + "heartbeat. Another settings or calibration save, its AT console, a ranging bench run or "
        + "settings it is still applying also prevent it.",
    Nv5ConfigResults.Busy => "The modem cannot start a save now: another settings or calibration "
        + "save, its AT console or a ranging bench run holds it, or it is still applying its "
        + "settings.",
    Nv5ConfigResults.StaleBoot or Nv5ConfigResults.StaleRevision =>
        "The bank changed since it was read. Read it again before saving.",
    Nv5ConfigResults.InvalidConfiguration => "The modem rejected the bank: it is damaged, made "
        + "for another modem, or holds a correction that is unchecked or synthetic.",
    Nv5ConfigResults.Incomplete => "The modem did not receive the whole bank.",
    Nv5ConfigResults.Expired or Nv5ConfigResults.TooLate => _reading
        ? "The modem's read session expired." : "The modem's save session expired.",
    Nv5ConfigResults.Unavailable or Nv5ConfigResults.Unsupported =>
        "The modem cannot save calibration right now.",
    // Refused at the modem's last check before writing: nothing reached its storage.
    Nv5ConfigResults.StorageFailed when LpsRover => "The modem did not write the bank: at its last "
        + "check before writing it could not save, for example because its flight controller was "
        + "no longer confirmed disarmed.",
    Nv5ConfigResults.StorageFailed => "The modem did not write the bank: at its last check before "
        + "writing it could not save.",
    Nv5ConfigResults.BadDigest => "The modem's validated bank differs from the one sent.",
    _ => $"The modem refused (result {result}).",
  };

  /// <summary>The last reply's refusal for this operation, or that the modem stopped
  /// answering.</summary>
  private string FailureText(byte operation) {
    // The last reply may belong to an earlier request: only a refusal of this one names a reason.
    Nv5ConfigResultMessage r = _client.Result;
    return (r.Operation == operation || r.Operation == Nv5ConfigOperations.Status)
        && r.Result > Nv5ConfigResults.Accepted
        ? RefusalText(r.Result) : "The modem stopped answering.";
  }

  private void Advance() {
    Nv5ConfigResultMessage r = _client.Result;
    Phase phase = _client.Phase;
    switch (_step) {
      case Step.Idle:
      case Step.Wait:
        return;
      case Step.Restart:
        // A probe answered from another boot than the one that committed: the modem restarted.
        if (_client.ProbedBoot != 0 && _client.ProbedBoot != _commitBoot && _target != null) {
          Restarted(_target);
        }
        return;
      case Step.Info:
        AdvanceInfo(r, phase);
        return;
      case Step.ReadBegin:
        AdvanceReadBegin(r, phase);
        return;
      case Step.Read:
        if (r.Operation == Nv5ConfigOperations.Read && r.Result > Nv5ConfigResults.Accepted) {
          Fail(RefusalText(r.Result));
          return;
        }
        if (phase is Phase.Error or Phase.Uncertain) {
          Fail("The modem stopped answering while it was read.");
        }
        return;
      case Step.ReadEnd:
        CompleteRead();
        return;
      case Step.Begin:
        if (phase == Phase.Staged) {
          _baseRevision = r.TransactionRevision;
          _step = Step.Stage;
          _index = 0;
          if (!_client.Stage("LENGTH", Nv5ConfigValueTypes.UInt32,
                  BitConverter.GetBytes((uint)RecordBytes), Now())) {
            Fail("The bank could not be sent.");
          }
          SetStatus("Sending the bank to the modem…");
          return;
        }
        _refusal = r.Operation == Nv5ConfigOperations.Begin ? r.Result : (byte)0;
        Finish(Outcome.NotSaved,
            $"{FailureText(Nv5ConfigOperations.Begin)} Nothing was saved.");
        return;
      case Step.Stage:
        AdvanceStage(r, phase);
        return;
      case Step.Validate:
        AdvanceValidate(r, phase);
        return;
      case Step.Commit:
        AdvanceCommit(r, phase);
        return;
      case Step.Recover:
        if (_recoveryAnswered) {
          BeginReadback();
        }
        return;
      case Step.Aborting:
        if (!_abortSent) {
          _abortSent = true;
          if (_client.Abort(Now())) {
            Pump();
            return;
          }
        }
        Finish(Outcome.NotSaved, _abortText);
        return;
    }
  }

  private void AdvanceInfo(Nv5ConfigResultMessage r, Phase phase) {
    if (phase == Phase.Ready
        || (_reading && phase is Phase.RestartRequired or Phase.Active)) {
      if (_reading) {
        _step = Step.ReadBegin;
        if (!_client.BeginRead(Nv5ConfigScopes.Committed, FreshNonce(), Now())) {
          Fail("The modem's calibration bank could not be opened for reading.");
        }
        return;
      }
      _step = Step.Begin;
      if (!_client.Begin(FreshNonce(), _expectedRevision, Now())) {
        Fail("The save could not be started.");
      }
      return;
    }
    if (phase == Phase.RestartRequired) {
      Finish(Outcome.NotSaved, "The modem is about to restart to use an earlier save. Try again "
          + "once it is back. Nothing was saved.");
      return;
    }
    Fail(r.Operation == Nv5ConfigOperations.Info && r.Result > Nv5ConfigResults.Accepted
        ? RefusalText(r.Result)
        : "The modem did not describe its calibration bank; it may not support calibration.");
  }

  private void AdvanceReadBegin(Nv5ConfigResultMessage r, Phase phase) {
    if (_client.SnapshotReady) {
      _partialResult = r;
      _partial = new byte[RecordBytes];
      Array.Clear(_partialWords);
      _partialActive = r.CommittedKnown != 0 && r.CommittedRevision == r.ActiveRevision
          && Same(r.CommittedDigest, r.ActiveDigest);
      _step = Step.Read;
      _index = 0;
      if (!_client.Read(0, Now())) {
        Fail("The calibration bank could not be read.");
      }
      return;
    }
    if (r.Operation == Nv5ConfigOperations.ReadBegin && r.Result == Nv5ConfigResults.Busy
        && _retries < BusyRetries) {
      // The modem serves one reader; another reader, or an earlier session whose end was lost,
      // holds it until its lease runs out.
      _retries++;
      _step = Step.Wait;
      _retryAt = Now() + BusyRetryMs;
      SetStatus("The modem's read session is in use; asking again…");
      return;
    }
    if (phase == Phase.Error && r.Operation == Nv5ConfigOperations.ReadBegin
        && r.Result <= Nv5ConfigResults.Accepted) {
      Fail("The modem's calibration catalogue is not the one this application knows.");
      return;
    }
    if (r.Result == Nv5ConfigResults.Accepted
        && r.Operation is Nv5ConfigOperations.ReadBegin or Nv5ConfigOperations.Status) {
      // The modem is still preparing its snapshot; the client asks until it is ready.
      return;
    }
    Fail(FailureText(Nv5ConfigOperations.ReadBegin));
  }

  private void AdvanceStage(Nv5ConfigResultMessage r, Phase phase) {
    if (r.Operation != Nv5ConfigOperations.Set || r.Result != Nv5ConfigResults.Ok
        || phase != Phase.Staged) {
      _refusal = r.Operation == Nv5ConfigOperations.Set ? r.Result : (byte)0;
      BeginAbort($"{FailureText(Nv5ConfigOperations.Set)} Nothing was saved.");
      return;
    }
    if (++_index <= Words) {
      if (!_client.Stage(ExpectedName(_index), Nv5ConfigValueTypes.UInt32,
              _record.AsSpan((_index - 1) * 4, 4).ToArray(), Now())) {
        Fail("The bank could not be sent.");
      }
      Changed?.Invoke();
      return;
    }
    _step = Step.Validate;
    if (!_client.Validate(Now())) {
      Fail("The bank could not be validated.");
    }
    SetStatus("The modem is checking the bank…");
  }

  private void AdvanceValidate(Nv5ConfigResultMessage r, Phase phase) {
    if (phase == Phase.Validating) {
      return;
    }
    if (phase != Phase.Validated) {
      _refusal = r.Result > Nv5ConfigResults.Accepted ? r.Result : (byte)0;
      BeginAbort($"{FailureText(Nv5ConfigOperations.Validate)} Nothing was saved.");
      return;
    }
    if (!Same(r.TransactionDigest, _expected)) {
      // The modem would commit what it validated; that must be exactly what was reviewed.
      BeginAbort("The modem validated a bank other than the one sent. Nothing was saved.");
      return;
    }
    _step = Step.Commit;
    _commitBoot = r.BootNonce;
    if (!_client.Commit(Now())) {
      BeginAbort("The save could not be committed. Nothing was saved.");
      return;
    }
    _commitSent = _radiosDown = true;
    _commitAt = Now();
    SetStatus("Saving: the modem stops its radios, writes the bank and restarts. The data link is "
        + "down until it is back…");
  }

  private void AdvanceCommit(Nv5ConfigResultMessage r, Phase phase) {
    if (phase == Phase.Committing) {
      return;
    }
    // A reply that shows the new bank committed means it was written, even when it refuses a
    // retried commit because the first one's reply was lost.
    bool reply = r.Operation is Nv5ConfigOperations.Commit or Nv5ConfigOperations.Status;
    bool committed = _client.DurableConfirmed
        || (reply && r.CommittedKnown != 0
            && (r.CommittedRevision == _baseRevision + 1 || Same(r.CommittedDigest, _expected)));
    if (committed && r.State == Nv5ConfigStates.CommittedNotActive) {
      // Stored but not running: the modem stops its radios and its watchdog restarts it, which
      // loads the bank. The read back follows that restart, as after any commit.
      _notActive = true;
      if (!_durableKnown) {
        _durable = _client.DurableConfirmed;
        _durableKnown = true;
      }
      AwaitRestart("Saved durably, but the modem could not start using the bank: it stops its "
          + "radios and restarts by itself to load it. The bank is read back once it is up…");
      return;
    }
    bool ownerLost = r.Result is Nv5ConfigResults.BadOwner or Nv5ConfigResults.BadSequence
        or Nv5ConfigResults.ConflictingRetry;
    bool refused = !committed && !ownerLost && r.Operation == Nv5ConfigOperations.Commit
        && r.Result > Nv5ConfigResults.Accepted && r.Result != Nv5ConfigResults.Indeterminate
        && r.CommittedKnown != 0 && r.CommittedRevision == _baseRevision
        && !Same(r.CommittedDigest, _expected);
    if (refused) {
      // Refused with the old bank still committed: nothing was written, though the modem may
      // still restart to put its radios back as they were.
      _refusal = r.Result;
      Finish(Outcome.NotSaved, $"{RefusalText(r.Result)} Nothing was saved; the modem may "
          + "restart to restore its radios.");
      return;
    }
    AwaitRestart(committed
        ? "Saved durably. The modem is restarting with its radios stopped; the bank is read back "
            + "once it is up…"
        : "The commit was sent but not confirmed. Waiting for the modem to restart, then reading "
            + "what it holds…");
  }

  private void TakeValue() {
    if (_client.TakeValue() is not { } value) {
      return;
    }
    bool metadata = _index > Words;
    bool readOnly = (value.Flags & Nv5ConfigValueFlags.ReadOnly) != 0;
    if (value.Index != _index || value.Name != ExpectedName(_index)
        || value.Type != Nv5ConfigValueTypes.UInt32 || value.Bytes.Length != 4
        || readOnly != metadata) {
      Fail("The modem's calibration catalogue is not the one this application knows.");
      return;
    }
    uint number = BitConverter.ToUInt32(value.Bytes);
    if (_index == 0) {
      if (number != RecordBytes) {
        Fail($"The modem reported a calibration bank of {number} bytes.");
        return;
      }
    } else if (!metadata) {
      value.Bytes.CopyTo(_partial, (_index - 1) * 4);
    } else {
      _partialWords[_index - Words - 1] = number;
    }
    if (++_index < Nv5ConfigurationClient.CalibrationEntries) {
      if (!_client.Read(_index, Now())) {
        Fail("The calibration bank could not be read.");
      }
    } else {
      _step = Step.ReadEnd;
      if (!_client.EndRead(Now())) {
        CompleteRead();
      }
    }
    Changed?.Invoke();
  }

  private void CompleteRead() {
    if (_index < Nv5ConfigurationClient.CalibrationEntries || _target == null) {
      return;
    }
    byte[] digest = Copy(_partialResult.SnapshotDigest);
    if (!Same(ResourceDigest(_partial), digest)) {
      if (_readback) {
        Finish(Outcome.Unknown, "The bank read back after the save does not match the modem's "
            + "digest: the outcome is unknown.");
      } else {
        Finish(Outcome.ReadFailed, "The bank read does not match the modem's digest. Read it "
            + "again.");
      }
      return;
    }
    _snapshot = new Snapshot((byte[])_target.Uid.Clone(), digest, _partial,
        _partialResult.BootNonce, _partialResult.SnapshotRevision, _partialWords[0],
        _partialWords[1], _partialWords[2], _partialWords[5],
        _partialWords[3] | ((ulong)_partialWords[4] << 32), _partialActive);
    _partial = [];
    if (!_readback) {
      Finish(Outcome.Read, _snapshot.Active ? "Read the bank the modem holds and runs."
          : "Read the bank the modem holds. It runs an earlier one until it restarts.");
      return;
    }
    if (Same(_snapshot.Record, _record) && Same(_snapshot.Digest, _expected)) {
      string running = _snapshot.Active ? ""
          : " It does not run the new bank yet; read the bank again once the modem is steady.";
      if (_durable) {
        Finish(Outcome.Saved, "Saved, restarted and read back: the modem holds exactly the new "
            + "bank." + running);
      } else {
        Finish(Outcome.Held, "The modem holds exactly the requested bank, read back after its "
            + "restart. This save's own receipt was lost, so it cannot be confirmed that this "
            + "save wrote it." + running);
      }
      return;
    }
    if (_durable) {
      Finish(Outcome.Unknown, "The modem confirmed the save, but the bank read back differs: the "
          + "outcome is unknown. Read the bank again.");
    } else if (_snapshot.BootNonce != _commitBoot) {
      Finish(Outcome.NotSaved, "The modem restarted without the new bank: the save did not take "
          + "effect.");
    } else {
      Finish(Outcome.Unknown, "The modem has not restarted and does not hold the new bank yet; "
          + "the save may still take effect. Read the bank again shortly.");
    }
  }

  private void Fail(string reason) {
    if (_reading) {
      EndRead();
    }
    if (_commitSent) {
      Finish(Outcome.Unknown, $"{reason} The commit was sent, so whether the bank was saved is "
          + "unknown. Read the bank again.");
      return;
    }
    if (_reading) {
      Finish(Outcome.ReadFailed, reason);
      return;
    }
    BeginAbort($"{reason} Nothing was saved.");
  }

  private void Finish(Outcome outcome, string text) {
    _step = Step.Idle;
    _outcome = outcome;
    _status = text;
    _commitSent = _radiosDown = false;
    // Nothing is resent once a session ends; a late reply then matches nothing.
    if (_client.Pending) {
      _client.Reset();
    }
    Changed?.Invoke();
    Finished?.Invoke(outcome);
  }

  private static byte[] Copy(byte[]? bytes) => bytes == null ? [] : (byte[])bytes.Clone();

  private static bool Same(byte[]? a, byte[]? b) =>
      a != null && b != null && a.AsSpan().SequenceEqual(b);
}
