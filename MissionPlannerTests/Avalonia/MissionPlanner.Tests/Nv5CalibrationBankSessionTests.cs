using System.Text;
using MissionPlanner.Services;
using Xunit;
using Outcome = MissionPlanner.Services.Nv5CalibrationBankSession.Outcome;
using Target = MissionPlanner.Services.Nv5ConfigurationClient.Target;

namespace MissionPlanner.Tests;

public class Nv5CalibrationBankSessionTests {
  /// <summary>The bank a save from the fake's first bank (generation 4, revision 4) must
  /// carry.</summary>
  private static byte[] NextEmpty => Nv5CalibrationBank.EncodeEmpty(5, 5);

  [Fact]
  public void A_read_assembles_the_exact_record_and_checks_the_modems_digest() {
    var bench = new CalibrationBench();
    bench.Modem.Committed = bench.Modem.Active = Nv5CalibrationBank.Rebase(
        Nv5CalibrationTestData.Radiated, 4, 6).Record;
    Assert.True(bench.ReadBank());
    Assert.Equal(Outcome.Read, bench.Session.LastOutcome);
    Nv5CalibrationBankSession.Snapshot snapshot = bench.Session.Current!;
    Assert.Equal(bench.Modem.Committed, snapshot.Record);
    Assert.Equal(Nv5CalibrationBankSession.ResourceDigest(bench.Modem.Committed),
        snapshot.Digest);
    Assert.Equal((4u, 6ul, 1u, 1u, 1u), (snapshot.Generation, snapshot.BankRevision,
        snapshot.Entries, snapshot.Envelope, snapshot.Payload));
    Assert.Equal(9ul, snapshot.Revision);
    Assert.True(snapshot.Active);
    Assert.Equal(519, bench.Modem.Reads);
    Assert.Equal(0ul, bench.Modem.ReadToken);
    // One damaged word: the snapshot no longer matches the modem's digest, and the last good
    // read stays.
    bench.Modem.CorruptWord = 100;
    Assert.True(bench.ReadBank());
    Assert.Equal(Outcome.ReadFailed, bench.Session.LastOutcome);
    Assert.Contains("digest", bench.Session.Status, StringComparison.Ordinal);
    Assert.Equal(bench.Modem.Committed, bench.Session.Current!.Record);
  }

  [Fact]
  public void A_save_stages_every_word_commits_the_validated_digest_and_reads_back() {
    var bench = new CalibrationBench();
    Assert.True(bench.ReadBank());
    Assert.True(bench.Session.Save(NextEmpty));
    Assert.True(bench.Pump(() => bench.Modem.Commits == 1));
    // LENGTH first, then every word in order; nothing is inherited from the old bank.
    Assert.Equal(513, bench.Modem.StagedNames.Count);
    Assert.Equal(("LENGTH", "W000", "W511"), (bench.Modem.StagedNames[0],
        bench.Modem.StagedNames[1], bench.Modem.StagedNames[^1]));
    Assert.True(bench.Pump(() => bench.Session.RadiosPaused && bench.Modem.RestartRequired));
    Assert.Contains("restarting", bench.Session.Status, StringComparison.Ordinal);
    bench.Restart();
    Assert.True(bench.Pump(() => !bench.Session.Busy));
    Assert.Equal(Outcome.Saved, bench.Session.LastOutcome);
    Assert.Contains("read back", bench.Session.Status, StringComparison.Ordinal);
    Assert.False(bench.Session.RadiosPaused);
    Assert.Equal(NextEmpty, bench.Modem.Committed);
    Assert.Equal(NextEmpty, bench.Session.Current!.Record);
    Assert.Equal(1, bench.Modem.Commits);
  }

  [Theory]
  [InlineData(true)]
  [InlineData(false)]
  public void A_lost_commit_reply_is_settled_by_what_the_modem_holds_after_restarting(
      bool applied) {
    var bench = new CalibrationBench();
    bench.Modem.DropCommitReply = true;
    bench.Modem.ApplyDroppedCommit = applied;
    Assert.True(bench.ReadBank());
    Assert.True(bench.Session.Save(NextEmpty));
    Assert.True(bench.Pump(() => bench.Modem.Commits >= 1));
    Assert.True(bench.Session.RadiosPaused);
    bench.Restart();
    int commits = bench.Modem.Commits;
    Assert.True(bench.Pump(() => !bench.Session.Busy));
    // The commit is never repeated on the new boot.
    Assert.Equal(commits, bench.Modem.Commits);
    if (applied) {
      // The modem holds what was asked for, but nothing proves this save wrote it.
      Assert.Equal(Outcome.Held, bench.Session.LastOutcome);
      Assert.Contains("receipt was lost", bench.Session.Status, StringComparison.Ordinal);
    } else {
      Assert.Equal(Outcome.NotSaved, bench.Session.LastOutcome);
      Assert.Contains("did not take effect", bench.Session.Status, StringComparison.Ordinal);
    }
  }

  [Fact]
  public void Another_validated_digest_is_never_committed() {
    var bench = new CalibrationBench();
    bench.Modem.WrongValidatedDigest = true;
    Assert.True(bench.ReadBank());
    Assert.True(bench.Session.Save(NextEmpty));
    Assert.True(bench.Pump(() => !bench.Session.Busy));
    Assert.Equal(Outcome.NotSaved, bench.Session.LastOutcome);
    Assert.Contains("other than the one sent", bench.Session.Status, StringComparison.Ordinal);
    Assert.Equal(0, bench.Modem.Commits);
    Assert.Equal(1, bench.Modem.Aborts);
  }

  public static TheoryData<byte, byte, byte, bool, string> Refusals => new() {
    { Nv5ConfigResults.Busy, Nv5ConfigResults.Ok, Nv5ConfigResults.Ok, false,
        "another settings or calibration save, its AT console or a ranging bench run" },
    // BUSY is every reason the modem will not take a writer; on a rover, first its FC.
    { Nv5ConfigResults.Busy, Nv5ConfigResults.Ok, Nv5ConfigResults.Ok, true,
        "flight controller is connected, identified and disarmed, with a fresh heartbeat" },
    { Nv5ConfigResults.Ok, Nv5ConfigResults.InvalidConfiguration, Nv5ConfigResults.Ok, false,
        "rejected the bank" },
    // Refused at the last check before writing, which a rover repeats for its FC: nothing reached
    // storage.
    { Nv5ConfigResults.Ok, Nv5ConfigResults.Ok, Nv5ConfigResults.StorageFailed, true,
        "did not write the bank: at its last check before writing it could not save, for "
            + "example because its flight controller was no longer confirmed disarmed" },
  };

  [Theory]
  [MemberData(nameof(Refusals))]
  public void Refusals_save_nothing_and_say_why(byte begin, byte validate, byte commit,
      bool rover, string text) {
    var bench = new CalibrationBench(rover: rover);
    bench.Modem.BeginResult = begin;
    bench.Modem.ValidateResult = validate;
    bench.Modem.CommitResult = commit;
    Assert.True(bench.ReadBank());
    Assert.True(bench.Session.Save(NextEmpty));
    Assert.True(bench.Pump(() => !bench.Session.Busy));
    Assert.Equal(Outcome.NotSaved, bench.Session.LastOutcome);
    Assert.Contains(text, bench.Session.Status, StringComparison.Ordinal);
    Assert.Contains("Nothing was saved", bench.Session.Status, StringComparison.Ordinal);
    Assert.Equal(commit == Nv5ConfigResults.Ok ? 0 : 1, bench.Modem.Commits);
    Assert.Equal(Nv5CalibrationBank.EncodeEmpty(4, 4), bench.Modem.Committed);
  }

  [Fact]
  public void The_modem_refuses_a_bank_its_own_admission_check_refuses() {
    var bench = new CalibrationBench();
    Assert.True(bench.ReadBank());
    // The synthetic bank, sealed as the next one: complete, but not admitted.
    Assert.True(bench.Session.Save(Nv5CalibrationBank.Rebase(Nv5CalibrationTestData.Synthetic,
        5, 5).Record));
    Assert.True(bench.Pump(() => !bench.Session.Busy));
    Assert.Equal(Outcome.NotSaved, bench.Session.LastOutcome);
    Assert.Contains("unchecked or synthetic", bench.Session.Status, StringComparison.Ordinal);
    Assert.Equal(Nv5ConfigResults.InvalidConfiguration, bench.Session.Refusal);
    Assert.Equal(0, bench.Modem.Commits);
    // A bank sealed under counters other than the next ones is stale.
    Assert.True(bench.Session.Save(Nv5CalibrationBank.EncodeEmpty(6, 6)));
    Assert.True(bench.Pump(() => !bench.Session.Busy));
    Assert.Contains("changed since it was read", bench.Session.Status, StringComparison.Ordinal);
  }

  [Fact]
  public void A_restart_before_the_commit_saves_nothing() {
    var bench = new CalibrationBench();
    Assert.True(bench.ReadBank());
    bench.BeforeAnswer = () => {
      if (bench.Modem.Sets == 100) {
        bench.BeforeAnswer = null;
        bench.Restart();
      }
    };
    Assert.True(bench.Session.Save(NextEmpty));
    Assert.True(bench.Pump(() => !bench.Session.Busy));
    Assert.Equal(Outcome.NotSaved, bench.Session.LastOutcome);
    Assert.Contains("before the save was committed", bench.Session.Status,
        StringComparison.Ordinal);
    Assert.Equal(0, bench.Modem.Commits);
  }

  [Fact]
  public void A_restart_during_the_read_back_reads_again_and_keeps_the_receipt() {
    var bench = new CalibrationBench();
    Assert.True(bench.ReadBank());
    Assert.True(bench.Session.Save(NextEmpty));
    Assert.True(bench.Pump(() => bench.Modem.RestartRequired));
    int reads = bench.Modem.Reads;
    bench.BeforeAnswer = () => {
      if (bench.Modem.Reads == reads + 100) {
        // A second restart while the bank is read back: the read starts again.
        bench.BeforeAnswer = null;
        bench.Restart();
      }
    };
    bench.Restart();
    Assert.True(bench.Pump(() => !bench.Session.Busy));
    Assert.Equal(Outcome.Saved, bench.Session.LastOutcome);
    Assert.StartsWith("Saved, restarted and read back", bench.Session.Status,
        StringComparison.Ordinal);
    Assert.Equal(1, bench.Modem.Commits);
    Assert.True(bench.Modem.Reads >= reads + 100 + 519);
  }

  [Fact]
  public void A_commit_retry_refused_after_the_commit_applied_is_never_called_not_saved() {
    var bench = new CalibrationBench();
    bench.Modem.OwnerLostAfterCommit = true;
    Assert.True(bench.ReadBank());
    Assert.True(bench.Session.Save(NextEmpty));
    // The retried commit is refused, but the reply shows the new bank committed.
    Assert.True(bench.Pump(() => bench.Modem.Commits >= 2
        && bench.Session.Status.Contains("restarting", StringComparison.Ordinal)),
        bench.Session.Status);
    Assert.True(bench.Session.Busy);
    bench.Restart();
    Assert.True(bench.Pump(() => !bench.Session.Busy));
    Assert.Equal(Outcome.Held, bench.Session.LastOutcome);
    Assert.Equal(NextEmpty, bench.Modem.Committed);
  }

  [Fact]
  public void Cancelling_while_staging_aborts_once_and_then_sends_nothing() {
    var bench = new CalibrationBench();
    Assert.True(bench.ReadBank());
    bench.BeforeAnswer = () => {
      if (bench.Modem.Sets == 50) {
        bench.BeforeAnswer = null;
        bench.Session.Cancel();
      }
    };
    Assert.True(bench.Session.Save(NextEmpty));
    Assert.True(bench.Pump(() => !bench.Session.Busy));
    Assert.Equal(Outcome.NotSaved, bench.Session.LastOutcome);
    Assert.Contains("stopped before the commit", bench.Session.Status, StringComparison.Ordinal);
    // The modem's writer is freed at once, not when its lease runs out.
    Assert.Equal(1, bench.Modem.Aborts);
    Assert.False(bench.Modem.Staged);
    Assert.Equal(0, bench.Modem.Commits);
    int sent = bench.FramesSent;
    bench.Wait(2500);
    Assert.Equal(sent, bench.FramesSent);
  }

  [Fact]
  public void A_busy_reader_is_asked_again_after_a_pause() {
    var bench = new CalibrationBench();
    bench.Modem.BusyReads = 2;
    Assert.True(bench.ReadBank());
    Assert.Equal(Outcome.Read, bench.Session.LastOutcome);
    Assert.Equal(3, bench.Modem.ReadBegins);
    Assert.Equal(1, bench.Modem.ReadEnds);
  }

  [Fact]
  public void A_confirmed_save_that_reads_back_differently_is_unknown() {
    var bench = new CalibrationBench();
    Assert.True(bench.ReadBank());
    Assert.True(bench.Session.Save(NextEmpty));
    Assert.True(bench.Pump(() => bench.Modem.RestartRequired));
    bench.Restart();
    bench.Modem.Committed = Nv5CalibrationBank.Rebase(Nv5CalibrationTestData.Radiated, 5, 5)
        .Record;
    Assert.True(bench.Pump(() => !bench.Session.Busy));
    Assert.Equal(Outcome.Unknown, bench.Session.LastOutcome);
    Assert.Contains("confirmed the save", bench.Session.Status, StringComparison.Ordinal);
  }

  [Fact]
  public void An_unanswered_commit_on_the_same_boot_is_unknown_not_not_saved() {
    var bench = new CalibrationBench();
    bench.Modem.DropCommitReply = true;
    bench.Modem.ApplyDroppedCommit = false;
    Assert.True(bench.ReadBank());
    Assert.True(bench.Session.Save(NextEmpty));
    Assert.True(bench.Pump(() => bench.Modem.Commits >= 1));
    // The route changes; the modem does not restart and still holds its stage.
    bench.Modem.Peer = bench.Modem.Peer with {
      TransportEpoch = bench.Modem.Peer.TransportEpoch + 1,
    };
    bench.Session.ObserveTarget(bench.Modem.Peer, bench.Uptime + 5000);
    Assert.True(bench.Pump(() => !bench.Session.Busy));
    Assert.Equal(Outcome.Unknown, bench.Session.LastOutcome);
    Assert.Contains("has not restarted", bench.Session.Status, StringComparison.Ordinal);
  }

  [Fact]
  public void A_commit_stored_but_not_active_is_read_back_after_the_modem_restarts_itself() {
    var bench = new CalibrationBench();
    bench.Modem.CommitNotActive = true;
    Assert.True(bench.ReadBank());
    int readsBefore = bench.Modem.ReadBegins;
    Assert.True(bench.Session.Save(NextEmpty));
    Assert.True(bench.Pump(() => bench.Session.Status.Contains("restarts by itself",
        StringComparison.Ordinal)), bench.Session.Status);
    // The modem's watchdog restarts it with its radios stopped; nothing is read before that.
    bench.Wait(1000);
    Assert.True(bench.Session.Busy);
    Assert.True(bench.Session.RadiosPaused);
    Assert.Equal(readsBefore, bench.Modem.ReadBegins);
    bench.Restart();
    Assert.True(bench.Pump(() => !bench.Session.Busy));
    Assert.Equal(Outcome.Saved, bench.Session.LastOutcome);
    Assert.StartsWith("Saved, restarted and read back", bench.Session.Status,
        StringComparison.Ordinal);
    Assert.DoesNotContain("restart the modem", bench.Session.Status, StringComparison.Ordinal);
    Assert.True(bench.Session.Current!.Active);
    Assert.Equal(NextEmpty, bench.Session.Current.Record);
  }

  /// <summary>The modem ran only briefly before the save: the first uptime seen from its new boot
  /// is higher than the last one from the old boot, on the same route.</summary>
  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public void A_restart_the_uptime_does_not_show_is_found_by_the_modems_boot_nonce(
      bool notActive) {
    var bench = new CalibrationBench(uptime: 3000);
    bench.Modem.CommitNotActive = notActive;
    Assert.True(bench.ReadBank());
    Assert.True(bench.Session.Save(NextEmpty));
    Assert.True(bench.Pump(() => bench.Modem.Commits == 1 && !bench.Modem.Staged));
    // The boot that committed answers the session's questions: nothing is read before it
    // restarts.
    int infos = bench.Modem.Infos;
    int readBegins = bench.Modem.ReadBegins;
    Assert.True(bench.Pump(() => bench.Modem.Infos >= infos + 2));
    Assert.True(bench.Session.Busy);
    Assert.True(bench.Session.RadiosPaused);
    Assert.Equal(readBegins, bench.Modem.ReadBegins);
    bench.Modem.Restart();
    bench.Uptime = 8000;
    bench.Session.ObserveTarget(bench.Modem.Peer, bench.Uptime);
    Assert.True(bench.Pump(() => !bench.Session.Busy), bench.Session.Status);
    Assert.Equal(Outcome.Saved, bench.Session.LastOutcome);
    Assert.StartsWith("Saved, restarted and read back", bench.Session.Status,
        StringComparison.Ordinal);
    Assert.Equal(NextEmpty, bench.Session.Current!.Record);
    Assert.True(bench.Session.Current.Active);
    Assert.Equal(1, bench.Modem.Commits);
  }

  [Fact]
  public void A_lost_reply_is_retried_with_the_same_bytes_and_applied_once() {
    var bench = new CalibrationBench();
    bench.Modem.DropSetReply = 100;
    Assert.True(bench.ReadBank());
    Assert.True(bench.Session.Save(NextEmpty));
    Assert.True(bench.Pump(() => bench.Modem.RestartRequired));
    Assert.Equal(513, bench.Modem.StagedNames.Count);
    bench.Restart();
    Assert.True(bench.Pump(() => !bench.Session.Busy));
    Assert.Equal(Outcome.Saved, bench.Session.LastOutcome);
    Assert.Equal(NextEmpty, bench.Modem.Committed);
  }

  [Fact]
  public void A_save_needs_a_read_of_the_bank_it_replaces() {
    var bench = new CalibrationBench();
    Assert.False(bench.Session.Save(NextEmpty));
    Assert.True(bench.ReadBank());
    Assert.False(bench.Session.Save([1, 2, 3]));
    Assert.True(bench.Session.Save(NextEmpty));
    Assert.False(bench.Session.Read());
    Assert.Equal(0, bench.Modem.Begins);
    Assert.True(bench.Pump(() => bench.Modem.Begins == 1));
  }

  /// <summary>
  /// With the firmware's calibration fixture given in MP_NV5_CALIBRATION_FIXTURE: its real
  /// calibration resource and commit-last storage take a checked bank for this modem and the
  /// empty bank that clears it, each through its restart, receipt and full read back, and refuse
  /// unchecked, synthetic and noncanonical banks before anything is written.
  /// </summary>
  [Fact]
  public void Real_firmware_calibration_resource_imports_clears_and_refuses_as_this_codec_does() {
    string? fixture = Environment.GetEnvironmentVariable("MP_NV5_CALIBRATION_FIXTURE");
    if (string.IsNullOrEmpty(fixture)) {
      return;
    }
    NvModemMavlinkDialect.Register();
    using var server = System.Diagnostics.Process.Start(
        new System.Diagnostics.ProcessStartInfo(fixture) {
          RedirectStandardInput = true,
          RedirectStandardOutput = true,
          UseShellExecute = false,
        })!;
    List<string> Lines(string line) {
      server.StandardInput.Write(line + "\n");
      server.StandardInput.Flush();
      var output = new List<string>();
      while (server.StandardOutput.ReadLine() is { } reply && reply.Trim() != ".") {
        output.Add(reply.Trim());
      }
      return output;
    }
    uint now = 1000;
    var session = new Nv5CalibrationBankSession(() => now);
    var queue = new Queue<Nv5ConfigurationFrame>();
    session.SendFrame += (frame, _) => queue.Enqueue(frame);
    // The fixture answers as system 10, component 11, with MCU UID "CALMODEMUID1".
    Target peer = new Nv5FakeCalibrationModem().Peer;
    bool Pump(Func<bool> done) {
      for (int step = 0; step < 200000 && !done(); step++) {
        if (!queue.TryDequeue(out Nv5ConfigurationFrame? frame)) {
          now += 20;
          session.Service();
          continue;
        }
        byte[] bytes = new MAVLink.MavlinkParse().GenerateMAVLinkPacket20(
            (MAVLink.MAVLINK_MSG_ID)frame.MessageId, frame.Payload, false, 255, 190);
        foreach (string reply in Lines($"{now} {Convert.ToHexString(bytes).ToLowerInvariant()}")) {
          session.Receive(new MAVLink.MavlinkParse().ReadPacket(
              new MemoryStream(Convert.FromHexString(reply)))!, peer.Route);
        }
      }
      return done();
    }
    void SaveAndRestart(byte[] record, bool uptimeFalls) {
      session.ObserveTarget(peer, 100000);
      Assert.True(session.Save(record), session.Status);
      // The modem's durable receipt of the commit, before it restarts.
      Assert.True(Pump(() => session.RadiosPaused
          && session.Status.StartsWith("Saved durably", StringComparison.Ordinal)),
          session.Status);
      Assert.Empty(Lines("REBOOT"));
      if (uptimeFalls) {
        peer = peer with { TransportEpoch = peer.TransportEpoch + 1 };
        session.ObserveTarget(peer, 10);
      } else {
        // The same route and a higher uptime: only the new boot nonce shows the restart.
        session.ObserveTarget(peer, 105000);
      }
      Assert.True(Pump(() => !session.Busy), session.Status);
      Assert.True(session.LastOutcome == Outcome.Saved, session.Status);
      // That receipt settled the outcome, not only the read back.
      Assert.StartsWith("Saved, restarted and read back", session.Status,
          StringComparison.Ordinal);
      Assert.Equal(record, session.Current!.Record);
    }
    void Refused(byte[] record) {
      Assert.NotEqual("", Nv5CalibrationBank.Refusal(record, peer.Uid));
      Assert.True(session.Save(record), session.Status);
      Assert.True(Pump(() => !session.Busy), session.Status);
      Assert.Equal(Outcome.NotSaved, session.LastOutcome);
      Assert.Contains("rejected the bank", session.Status, StringComparison.Ordinal);
    }

    session.ObserveTarget(peer, 100000);
    Assert.True(session.Read());
    Assert.True(Pump(() => !session.Busy), session.Status);
    Assert.Equal(Outcome.Read, session.LastOutcome);
    Assert.Equal(Nv5CalibrationBankView.Kind.Empty,
        Nv5CalibrationBank.Inspect(session.Current!.Record, peer.Uid).Status);
    // A checked, measured bank for this modem is admitted, as is the empty bank that clears it;
    // each carries the next generation and revision.
    Nv5CalibrationBankSession.Snapshot before = session.Current;
    SaveAndRestart(Nv5CalibrationBank.Rebase(Nv5CalibrationTestData.Radiated,
        before.Generation + 1, before.BankRevision + 1).Record, true);
    Assert.Equal(1u, session.Current.Entries);
    Nv5CalibrationBankView stored = Nv5CalibrationBank.Inspect(session.Current.Record, peer.Uid);
    Assert.Equal((Nv5CalibrationBankView.Kind.Valid, true), (stored.Status,
        stored.BelongsToDevice));
    before = session.Current;
    SaveAndRestart(Nv5CalibrationBank.EncodeEmpty(before.Generation + 1, before.BankRevision + 1),
        false);
    Assert.Equal((0u, before.Generation + 1), (session.Current.Entries,
        session.Current.Generation));
    // Two radios of this modem, one of them on 29 HF carriers in extended mode.
    before = session.Current;
    byte[] twoRadios = Nv5CalibrationBank.Rebase(Nv5CalibrationTestData.TwoRadios,
        before.Generation + 1, before.BankRevision + 1).Record;
    SaveAndRestart(twoRadios, true);
    Assert.Equal(2u, session.Current.Entries);

    // An unchecked synthetic correction is refused before anything is written.
    before = session.Current;
    Refused(Nv5CalibrationBank.Rebase(Nv5CalibrationTestData.Synthetic, before.Generation + 1,
        before.BankRevision + 1).Record);
    // Another spelling of a bank is refused as damaged, as this codec refuses it: a negative zero
    // for the first entry's offset or either variance, or an assembly ID on a radio whose
    // corrections are all connector pairs.
    byte[] next = Nv5CalibrationBank.Rebase(Nv5CalibrationTestData.TwoRadios,
        before.Generation + 1, before.BankRevision + 1).Record;
    foreach (int field in (int[])[108, 116, 124]) {
      byte[] form = (byte[])next.Clone();
      Array.Clear(form, 576 + field, 7);
      form[576 + field + 7] = 0x80;
      Nv5CalibrationBankTests.Reseal(form);
      Refused(form);
    }
    byte[] assembly = (byte[])next.Clone();
    assembly[128 + 48] = 0x37;
    Nv5CalibrationBankTests.Reseal(assembly);
    Refused(assembly);
    // Nothing refused reached the modem's storage.
    Assert.True(session.Read());
    Assert.True(Pump(() => !session.Busy), session.Status);
    Assert.Equal(twoRadios, session.Current.Record);
    server.StandardInput.Close();
    Assert.True(server.WaitForExit(10_000));
    Assert.Equal(0, server.ExitCode);
  }

  [Fact]
  public void A_modem_without_the_capability_or_on_a_relay_is_not_asked() {
    var bench = new CalibrationBench();
    bench.Session.ObserveTarget(bench.Modem.Peer with {
      Uid = [.. Enumerable.Repeat((byte)9, 18)],
      Capabilities = NvModemCapabilities.ConfigurationTransactions,
    }, 1000);
    Assert.False(bench.Session.Read());
    Assert.Equal("This modem does not offer calibration transactions.", bench.Session.Status);
    bench.Session.ObserveTarget(bench.Modem.Peer with {
      Uid = [.. Enumerable.Repeat((byte)8, 18)],
      ViaHub = true,
    }, 1000);
    Assert.False(bench.Session.Read());
    Assert.Contains("Connect directly to the modem", bench.Session.Status,
        StringComparison.Ordinal);
    Assert.Equal(0, bench.FramesSent);
  }
}

/// <summary>Answers one calibration session's frames with a fake modem, one request at a time,
/// and lets the session's time pass while nothing is in flight.</summary>
internal sealed class CalibrationBench {
  private readonly Queue<Nv5ConfigurationFrame> _queue = new();
  private uint _now = 1000;

  internal CalibrationBench(Nv5FakeCalibrationModem? modem = null, bool rover = false,
      uint uptime = 100000) {
    Modem = modem ?? new Nv5FakeCalibrationModem();
    Uptime = uptime;
    Session = new Nv5CalibrationBankSession(() => _now) { LpsRover = rover };
    Session.SendFrame += (frame, _) => {
      _queue.Enqueue(frame);
      FramesSent++;
    };
    Session.ObserveTarget(Modem.Peer, Uptime);
  }

  internal Nv5FakeCalibrationModem Modem { get; }
  internal Nv5CalibrationBankSession Session { get; }
  internal uint Uptime { get; set; }
  internal int FramesSent { get; private set; }
  internal uint Now => _now;

  /// <summary>Called before each request is answered; a test may restart the modem from
  /// here.</summary>
  internal Action? BeforeAnswer { get; set; }

  internal bool ReadBank() {
    Assert.True(Session.Read(), Session.Status);
    return Pump(() => !Session.Busy);
  }

  internal bool Pump(Func<bool> done, int steps = 200000) {
    for (int step = 0; step < steps && !done(); step++) {
      if (_queue.TryDequeue(out Nv5ConfigurationFrame? frame)) {
        BeforeAnswer?.Invoke();
        foreach (MAVLink.MAVLinkMessage reply in Modem.Answer(frame)) {
          Session.Receive(reply, Modem.Peer.Route);
        }
        continue;
      }
      _now += 20;
      Session.Service();
    }
    return done();
  }

  /// <summary>Lets time pass, servicing the session as its owner does, without answering
  /// anything.</summary>
  internal void Wait(uint milliseconds) {
    for (uint waited = 0; waited < milliseconds; waited += 20) {
      _now += 20;
      Session.Service();
      _queue.Clear();
    }
  }

  /// <summary>The server-owned restart: the modem comes back on a new boot, seen as a fall in
  /// uptime on a new transport epoch.</summary>
  internal void Restart() {
    Modem.Restart();
    Modem.Peer = Modem.Peer with { TransportEpoch = Modem.Peer.TransportEpoch + 1 };
    Uptime = 50;
    Session.ObserveTarget(Modem.Peer, Uptime);
  }
}

/// <summary>
/// In-process modem serving one calibration bank behind the NV5_CAL_* transaction messages, with
/// the server's rules the session depends on: boot binding, stop-and-wait sequences with
/// idempotent retries, validation reported through STATUS, its own admission check, one reader,
/// and receipts lost at a restart.
/// </summary>
internal sealed class Nv5FakeCalibrationModem {
  private const string Metadata = "ENVELOPE,PAYLOAD,GENERATION,REV_LO,REV_HI,ENTRIES";
  private static readonly int[] MetadataOffsets = [4, 6, 12, 16, 20, 90];
  private static readonly int[] MetadataSizes = [2, 2, 4, 4, 4, 1];

  private readonly HashSet<int> _covered = [];
  private ulong _token;
  private ulong _clientNonce;
  private ulong _readToken;
  private ulong _nextToken = 700;
  private ulong _receiptBoot;
  private ulong _receiptToken;
  private ulong _receiptNonce;
  private uint _nextSequence = 1;
  private uint _lastSetSequence;
  private byte _receiptState = Nv5ConfigStates.CommittedRestartRequired;
  private byte[] _readSnapshot = [];
  private ulong _readRevision;
  private byte _validation = Nv5ConfigResults.Ok;

  internal Nv5FakeCalibrationModem() {
    Active = Committed;
  }

  internal Target Peer { get; set; } = new(
      [.. Nv5CalibrationTestData.FixtureUid, 1, 2, 3, 4, 5, 6], "route", 1,
      NvModemCapabilities.ConfigurationTransactions | NvModemCapabilities.CalibrationTransactions,
      10, 11, true);

  internal byte[] Committed { get; set; } = Nv5CalibrationBank.EncodeEmpty(4, 4);
  internal byte[] Active { get; set; }
  internal byte[] Candidate { get; private set; } = [];
  internal ulong Boot { get; private set; } = 0x5100000000000001UL;
  /// <summary>The resource revision, which counts commits; distinct from the bank's own
  /// revision.</summary>
  internal ulong Revision { get; private set; } = 9;
  internal ulong ActiveRevision { get; private set; } = 9;
  internal ulong ReadToken => _readToken;
  internal bool Staged { get; private set; }
  internal bool RestartRequired { get; private set; }
  private bool _validated;
  private bool _validating;

  // Faults to inject.
  internal byte BeginResult { get; set; } = Nv5ConfigResults.Ok;
  internal byte ValidateResult { get; set; } = Nv5ConfigResults.Ok;
  internal byte CommitResult { get; set; } = Nv5ConfigResults.Ok;
  /// <summary>Every reply to the commit is lost; <see cref="ApplyDroppedCommit"/> says whether it
  /// was applied.</summary>
  internal bool DropCommitReply { get; set; }
  internal bool ApplyDroppedCommit { get; set; } = true;
  internal bool WrongValidatedDigest { get; set; }
  /// <summary>The commit applies but its reply is lost, and a retry is refused as from another
  /// owner.</summary>
  internal bool OwnerLostAfterCommit { get; set; }
  /// <summary>The commit is stored but cannot be made active; the test drives the watchdog
  /// restart.</summary>
  internal bool CommitNotActive { get; set; }
  /// <summary>Answers this many more READ_BEGIN requests with BUSY.</summary>
  internal int BusyReads { get; set; }
  /// <summary>Loses the reply to this SET (counted from 1) once.</summary>
  internal int DropSetReply { get; set; }
  internal int CorruptWord { get; set; } = -1;

  // What happened.
  internal int Begins { get; private set; }
  internal int Commits { get; private set; }
  internal int Reads { get; private set; }
  internal int Sets { get; private set; }
  internal int Aborts { get; private set; }
  internal int ReadBegins { get; private set; }
  internal int ReadEnds { get; private set; }
  internal int Infos { get; private set; }
  internal List<string> StagedNames { get; } = [];

  /// <summary>The server-owned restart after a commit: a new boot runs what is
  /// committed.</summary>
  internal void Restart() {
    Boot += 0x10000;
    Active = Committed;
    ActiveRevision = Revision;
    _token = _readToken = 0;
    Staged = _validated = _validating = RestartRequired = false;
    // Receipts are not durable across a reboot.
    _receiptBoot = _receiptToken = _receiptNonce = 0;
  }

  internal List<MAVLink.MAVLinkMessage> Answer(Nv5ConfigurationFrame request) {
    var replies = new List<MAVLink.MAVLinkMessage>();
    var r = new Nv5CalResultMessage {
      BootNonce = Boot,
      CommittedRevision = Revision,
      ActiveRevision = ActiveRevision,
      CommittedDigest = Nv5CalibrationBank.ResourceDigest(Committed),
      ActiveDigest = Nv5CalibrationBank.ResourceDigest(Active),
      TransactionDigest = new byte[32],
      SnapshotDigest = new byte[32],
      ErrorName = new byte[16],
      CatalogId = Nv5ConfigurationClient.CalibrationCatalog,
      SettingCount = Nv5ConfigurationClient.CalibrationEntries,
      CommittedKnown = 1,
      Capabilities = 3,
      RestartRequired = (byte)(RestartRequired ? 1 : 0),
      TargetSystem = 255,
      TargetComponent = 190,
      SchemaVersion = 1,
      State = Staged
          ? (_validated ? Nv5ConfigStates.Validated : Nv5ConfigStates.Staged)
          : Nv5ConfigStates.Idle,
    };
    void Reply() => replies.Add(Encode(NvModemMessageIds.Nv5CalResult, r));
    if (request.Payload is Nv5CalItemMessage item) {
      Sets++;
      r.ClientNonce = item.ClientNonce;
      r.Token = item.Token;
      r.Sequence = item.Sequence;
      r.Operation = Nv5ConfigOperations.Set;
      r.TransactionRevision = Revision;
      string name = Encoding.ASCII.GetString(item.Name).TrimEnd('\0');
      if (item.BootNonce != Boot) {
        r.Result = Nv5ConfigResults.StaleBoot;
        Reply();
        return replies;
      }
      if (Staged && item.Token == _token && item.Sequence == _lastSetSequence
          && item.Sequence != 0) {
        // The identical last request again: answered as before, applied once.
        r.NextSequence = _nextSequence;
        r.State = Nv5ConfigStates.Staged;
        Reply();
        return replies;
      }
      if (!Staged || item.Token != _token || item.Sequence != _nextSequence
          || item.ValueType != Nv5ConfigValueTypes.UInt32 || item.Length != 4) {
        r.Result = Nv5ConfigResults.BadSequence;
        r.NextSequence = _nextSequence;
        Reply();
        return replies;
      }
      StagedNames.Add(name);
      if (name == "LENGTH") {
        _covered.Add(-1);
      } else if (name.Length == 4 && name[0] == 'W') {
        int word = int.Parse(name[1..], System.Globalization.CultureInfo.InvariantCulture);
        Array.Copy(item.Data, 0, Candidate, word * 4, 4);
        _covered.Add(word);
      }
      _validated = _validating = false;
      _lastSetSequence = item.Sequence;
      _nextSequence = item.Sequence + 1;
      r.NextSequence = _nextSequence;
      r.State = Nv5ConfigStates.Staged;
      if (DropSetReply != 0 && Sets == DropSetReply) {
        DropSetReply = 0;
        return replies;
      }
      Reply();
      return replies;
    }
    var control = (Nv5CalControlMessage)request.Payload;
    r.ClientNonce = control.ClientNonce;
    r.Token = control.Token;
    r.Sequence = control.Sequence;
    r.Operation = control.Operation;
    r.Scope = control.Scope;
    r.NextSequence = _nextSequence;
    if (control.Operation != Nv5ConfigOperations.Info && control.BootNonce != Boot) {
      r.Result = Nv5ConfigResults.StaleBoot;
      Reply();
      return replies;
    }
    switch (control.Operation) {
      case Nv5ConfigOperations.Info:
        Infos++;
        break;
      case Nv5ConfigOperations.ReadBegin:
        ReadBegins++;
        if (BusyReads != 0 || _readToken != 0) {
          if (BusyReads != 0) {
            BusyReads--;
          }
          r.Result = Nv5ConfigResults.Busy;
          r.Token = 0;
          break;
        }
        _readToken = _nextToken++;
        _readSnapshot = Committed;
        _readRevision = Revision;
        r.Token = _readToken;
        r.SnapshotRevision = _readRevision;
        r.SnapshotDigest = Nv5CalibrationBank.ResourceDigest(Committed);
        break;
      case Nv5ConfigOperations.Read:
        if (control.Token != _readToken
            || control.Index >= Nv5ConfigurationClient.CalibrationEntries) {
          r.Result = Nv5ConfigResults.NotFound;
          break;
        }
        Reads++;
        r.SnapshotRevision = _readRevision;
        Reply();
        replies.Add(Value(control));
        return replies;
      case Nv5ConfigOperations.ReadEnd:
        ReadEnds++;
        if (control.Token != _readToken) {
          r.Result = Nv5ConfigResults.NotFound;
        }
        _readToken = 0;
        break;
      case Nv5ConfigOperations.Begin:
        Begins++;
        if (BeginResult != Nv5ConfigResults.Ok || control.ExpectedRevision != Revision) {
          r.Result = BeginResult != Nv5ConfigResults.Ok
              ? BeginResult : Nv5ConfigResults.StaleRevision;
          r.Token = 0;
          break;
        }
        _token = _nextToken++;
        _clientNonce = control.ClientNonce;
        _nextSequence = 1;
        _lastSetSequence = 0;
        Staged = true;
        _validated = _validating = false;
        _covered.Clear();
        StagedNames.Clear();
        Candidate = new byte[Nv5CalibrationBank.RecordBytes];
        r.Token = _token;
        r.NextSequence = 1;
        r.TransactionRevision = Revision;
        r.State = Nv5ConfigStates.Staged;
        break;
      case Nv5ConfigOperations.Validate: {
        // Accepted now, decided on the next STATUS, as the modem digests in steps.
        r.TransactionRevision = Revision;
        _nextSequence = control.Sequence + 1;
        r.NextSequence = _nextSequence;
        bool complete = _covered.Count == 513;
        bool next = Field(Candidate, 12, 4) == Field(Committed, 12, 4) + 1
            && Field(Candidate, 16, 8) == Field(Committed, 16, 8) + 1;
        bool admitted = Nv5CalibrationBank.ValidateEnvelope(Candidate) == Nv5BankStatus.Ok
            && Nv5CalibrationBank.InspectPayload(Candidate, Peer.Uid.AsSpan(0, 12))
                == Nv5BankStatus.Ok;
        _validation = !complete ? Nv5ConfigResults.Incomplete
            : !next ? Nv5ConfigResults.StaleRevision
            : !admitted ? Nv5ConfigResults.InvalidConfiguration
            : ValidateResult;
        _validating = true;
        _validated = false;
        r.Result = Nv5ConfigResults.Accepted;
        r.State = Nv5ConfigStates.Validating;
        break;
      }
      case Nv5ConfigOperations.Commit: {
        Commits++;
        bool matches = _validated && control.Digest.AsSpan().SequenceEqual(
            Nv5CalibrationBank.ResourceDigest(Candidate));
        if (DropCommitReply) {
          // The link loses every reply to this commit, retries included; whether the modem
          // applied it is up to the test. The receipt stays for this boot.
          if (matches && ApplyDroppedCommit) {
            Apply(control.Sequence);
          }
          return replies;
        }
        if (OwnerLostAfterCommit) {
          if (matches) {
            Apply(control.Sequence);
            return replies;
          }
          // A retry after the reply was lost: refused, but the reply shows what is committed.
          r.Result = Nv5ConfigResults.BadOwner;
          r.State = _receiptState;
          r.CommittedRevision = Revision;
          r.CommittedDigest = Nv5CalibrationBank.ResourceDigest(Committed);
          break;
        }
        _nextSequence = control.Sequence + 1;
        r.NextSequence = _nextSequence;
        if (!matches || CommitResult != Nv5ConfigResults.Ok) {
          r.Result = CommitResult != Nv5ConfigResults.Ok ? CommitResult
              : Nv5ConfigResults.BadDigest;
          break;
        }
        Apply(control.Sequence);
        FillReceipt(ref r, control.Sequence);
        break;
      }
      case Nv5ConfigOperations.Status:
        if (control.Token != 0 && control.Token == _receiptToken && _receiptBoot != 0) {
          FillReceipt(ref r, control.Sequence);
        } else if (control.Token != 0 && control.Token == _token && Staged) {
          if (_validating) {
            _validating = false;
            _validated = _validation == Nv5ConfigResults.Ok;
            if (_validated) {
              byte[] digest = Nv5CalibrationBank.ResourceDigest(Candidate);
              if (WrongValidatedDigest) {
                digest[0] ^= 1;
              }
              r.TransactionDigest = digest;
            } else {
              r.Result = _validation;
            }
          }
          r.TransactionRevision = Revision;
          r.State = _validated ? Nv5ConfigStates.Validated : Nv5ConfigStates.Staged;
        } else if (control.Token != 0 && control.Token == _readToken) {
          r.SnapshotRevision = _readRevision;
          r.SnapshotDigest = Nv5CalibrationBank.ResourceDigest(_readSnapshot);
        } else {
          r.Result = Nv5ConfigResults.NotFound;
          r.State = Nv5ConfigStates.Idle;
        }
        break;
      case Nv5ConfigOperations.Abort:
        Aborts++;
        if (control.Token != _token || !Staged) {
          r.Result = Nv5ConfigResults.NotFound;
          break;
        }
        Staged = _validated = _validating = false;
        _token = 0;
        r.State = Nv5ConfigStates.Aborted;
        break;
      default:
        r.Result = Nv5ConfigResults.Unsupported;
        break;
    }
    Reply();
    return replies;
  }

  private static ulong Field(byte[] record, int offset, int size) {
    ulong value = 0;
    for (int i = 0; i < size; i++) {
      value |= (ulong)record[offset + i] << (8 * i);
    }
    return value;
  }

  private void Apply(uint sequence) {
    Committed = Candidate;
    Revision++;
    RestartRequired = !CommitNotActive;
    _receiptState = CommitNotActive ? Nv5ConfigStates.CommittedNotActive
        : Nv5ConfigStates.CommittedRestartRequired;
    _receiptBoot = Boot;
    _receiptToken = _token;
    _receiptNonce = _clientNonce;
    _ = sequence;
    Staged = _validated = _validating = false;
  }

  /// <summary>The commit's durable receipt; a STATUS echoes its own request sequence.</summary>
  private void FillReceipt(ref Nv5CalResultMessage r, uint sequence) {
    byte[] committed = Nv5CalibrationBank.ResourceDigest(Committed);
    r.Result = Nv5ConfigResults.Ok;
    r.ReceiptBootNonce = _receiptBoot;
    r.Token = _receiptToken;
    r.ClientNonce = _receiptNonce;
    r.Sequence = sequence;
    r.TransactionRevision = Revision;
    r.CommittedRevision = Revision;
    r.TransactionDigest = committed;
    r.CommittedDigest = committed;
    r.State = _receiptState;
  }

  private MAVLink.MAVLinkMessage Value(Nv5CalControlMessage control) {
    string name = "LENGTH";
    uint number = Nv5CalibrationBank.RecordBytes;
    byte flags = Nv5ConfigValueFlags.Supported;
    if (control.Index is >= 1 and <= 512) {
      int word = control.Index - 1;
      name = $"W{word:D3}";
      number = (uint)Field(_readSnapshot, word * 4, 4);
      if (word == CorruptWord) {
        number ^= 0x01000000u;
      }
    } else if (control.Index > 512) {
      int m = control.Index - 513;
      name = Metadata.Split(',')[m];
      number = (uint)Field(_readSnapshot, MetadataOffsets[m], MetadataSizes[m]);
      flags |= Nv5ConfigValueFlags.ReadOnly;
    }
    var value = new Nv5CalValueMessage {
      BootNonce = Boot,
      ClientNonce = control.ClientNonce,
      Token = _readToken,
      Revision = _readRevision,
      Sequence = control.Sequence,
      CatalogId = Nv5ConfigurationClient.CalibrationCatalog,
      Index = control.Index,
      SettingCount = Nv5ConfigurationClient.CalibrationEntries,
      SettingId = (ushort)(control.Index + 1),
      TotalLength = 4,
      Length = 4,
      ValueType = Nv5ConfigValueTypes.UInt32,
      Flags = flags,
      Scope = control.Scope,
      TargetSystem = 255,
      TargetComponent = 190,
      SchemaVersion = 1,
      Name = new byte[16],
      Data = new byte[48],
    };
    Encoding.ASCII.GetBytes(name).CopyTo(value.Name, 0);
    BitConverter.GetBytes(number).CopyTo(value.Data, 0);
    return Encode(NvModemMessageIds.Nv5CalValue, value);
  }

  private MAVLink.MAVLinkMessage Encode(uint id, object payload) {
    NvModemMavlinkDialect.Register();
    byte[] bytes = new MAVLink.MavlinkParse().GenerateMAVLinkPacket20(
        (MAVLink.MAVLINK_MSG_ID)id, payload, false, Peer.System, Peer.Component);
    return new MAVLink.MavlinkParse().ReadPacket(new MemoryStream(bytes))!;
  }
}
