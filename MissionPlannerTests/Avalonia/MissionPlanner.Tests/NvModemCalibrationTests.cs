using System.Text.Json.Nodes;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MissionPlanner.Services;
using MissionPlanner.ViewModels.Setup;
using MissionPlanner.Views.Setup;
using Xunit;
using Outcome = MissionPlanner.Services.Nv5CalibrationBankSession.Outcome;

namespace MissionPlanner.Tests;

/// <summary>The calibration window of one modem, served by an in-process calibration
/// resource.</summary>
public class NvModemCalibrationTests {
  [Fact]
  public void The_window_reads_exports_and_clears_a_bank() {
    var bench = new CalibrationWindowBench();
    Assert.True(bench.Settled());
    NvModemCalibrationViewModel window = bench.Window;
    Assert.Equal(Outcome.Read, window.Session.LastOutcome);
    Assert.Equal("Bank: no calibration, so ranges are raw; revision 4, the modem runs it.",
        window.BankState);
    Assert.True(window.CanRead && window.CanExport && window.CanImport && window.CanClear);
    Assert.False(window.HasHint);
    Assert.StartsWith("Envelope 1, payload 1, digest ", window.BankDetails,
        StringComparison.Ordinal);

    string directory = Directory.CreateTempSubdirectory("calibration-").FullName;
    try {
      string path = Path.Combine(directory, "bank.json");
      Assert.True(window.ExportBank(path));
      Assert.Equal($"Exported the bank as read to {path}.", window.Status);
      JsonObject document = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
      Assert.Equal("nv5-calibration-bank", (string?)document["format"]);
      Assert.Equal(1, (int?)document["version"]);
      Assert.Contains("device record only", (string?)document["contents"],
          StringComparison.Ordinal);
      Assert.Equal(bench.Modem.Committed, Convert.FromHexString((string)document["record"]!));
      Assert.Equal(Nv5CalibrationBankTests.Hex(Nv5CalibrationBank.ResourceDigest(
          bench.Modem.Committed)), (string?)document["read"]!["digest"]);
      Assert.Equal(Nv5CalibrationBankTests.Hex(bench.Modem.Peer.Uid),
          (string?)document["modem"]!["uid"]);
      Assert.Equal(new[] { path }, Directory.GetFiles(directory));
    } finally {
      Directory.Delete(directory, recursive: true);
    }

    // Clearing saves the empty bank under the next generation and revision.
    Assert.True(window.ClearBank().GetAwaiter().GetResult());
    string question = Assert.Single(bench.Questions);
    Assert.Contains("stops the modem's radios", question, StringComparison.Ordinal);
    Assert.True(bench.Pump(() => window.Session.RadiosPaused && bench.Modem.RestartRequired));
    Assert.Contains("stopped its radios", window.RadiosPaused, StringComparison.Ordinal);
    Assert.True(window.HasRadiosPaused);
    Assert.False(window.CanClose);
    Assert.NotNull(window.CloseTip);
    // Closing now would hide whether the save took effect: the window waits, then closes.
    Assert.False(window.TryClose());
    Assert.Contains("closes once", window.Status, StringComparison.Ordinal);
    Assert.False(bench.Closed);
    bench.RestartModem();
    Assert.True(bench.Settled());
    Assert.True(bench.Closed);
    Assert.Equal(Outcome.Saved, window.Session.LastOutcome);
    Assert.Equal(Nv5CalibrationBank.EncodeEmpty(5, 5), bench.Modem.Committed);
    Assert.False(window.HasRadiosPaused);
    Assert.True(window.CanClose);
    Assert.Null(window.CloseTip);
    Assert.True(window.TryClose());
  }

  [Fact]
  public void Declining_a_clear_or_an_import_sends_nothing() {
    var bench = new CalibrationWindowBench { Yes = false };
    Assert.True(bench.Settled());
    Assert.False(bench.Window.ClearBank().GetAwaiter().GetResult());
    Assert.Equal("Nothing was cleared.", bench.Window.Status);
    string directory = Directory.CreateTempSubdirectory("calibration-").FullName;
    try {
      string path = Path.Combine(directory, "bank.bin");
      File.WriteAllBytes(path, Nv5CalibrationTestData.Radiated);
      Assert.False(bench.Window.ImportBank(path).GetAwaiter().GetResult());
      Assert.Equal("Nothing was imported.", bench.Window.Status);
    } finally {
      Directory.Delete(directory, recursive: true);
    }
    Assert.Equal(2, bench.Questions.Count);
    Assert.False(bench.Pump(() => bench.Modem.Begins != 0, steps: 200));
  }

  [Fact]
  public void A_decoded_bank_shows_plane_evidence_and_both_uncertainties_apart() {
    var bench = new CalibrationWindowBench(modem => modem.Committed = modem.Active =
        Nv5CalibrationBank.Rebase(Nv5CalibrationTestData.TwoRadios, 4, 6).Record);
    Assert.True(bench.Settled());
    NvModemCalibrationViewModel window = bench.Window;
    Assert.Equal("Bank: 2 corrections stored, revision 6, generation 4; the modem runs it.",
        window.BankState);
    Assert.False(window.BankDetailsProblem);
    Assert.Equal(2, window.Entries.Count);
    NvCalibrationEntryRow first = window.Entries[0];
    Assert.Equal(("Radio 1 · measures", "UID 02000000…005a · Radio 1 · answers",
        "RF connectors", "Conducted · checked"), (first.Radio, first.OtherEnd, first.Plane,
        first.Evidence));
    Assert.Equal("MCU UID 02000000000000000000005a, path 2TRX.J3.", first.OtherEndTip);
    Assert.Contains("LPS does not use it", first.UseTip, StringComparison.Ordinal);
    Assert.Equal(("0.5000", "0.050 m (0.0025 m²)", "0.000 m (0 m²)"), (first.Offset,
        first.BurstSigma, first.PersistentSigma));
    NvCalibrationEntryRow second = window.Entries[1];
    Assert.Equal(("Radio 2 · answers", "UID 02000000…005a · Radio 2 · measures",
        "Whole assembly", "Radiated · checked"), (second.Radio, second.OtherEnd, second.Plane,
        second.Evidence));
    Assert.Contains("LPS and distance", second.UseTip, StringComparison.Ordinal);
    Assert.Equal(("-0.0000", "0.000 m (1e-09 m²)", "1.500 m (2.25 m²)"), (second.Offset,
        second.BurstSigma, second.PersistentSigma));
    // The selected correction's conditions and identity stand below the table.
    Assert.Same(first, window.SelectedEntry);
    Assert.Equal("Holds for: 1.00 to 2500.00 m, RSSI -120 to 30 dBm, bursts up to 0.000 s. "
        + "Profile: SF8, 1000 kHz, normal mode, 3 exchanges, -9 dBm, 3 carriers; persistent part "
        + "added once to the field's surveyed beacon bias. Calibration ID: "
        + "11111111111111111111111111111111.", window.EntryDetails);
    window.SelectedEntry = second;
    Assert.Contains("SF10, 500 kHz, extended mode, 29 exchanges, -3 dBm, 29 carriers; persistent "
        + "part added as a joint envelope for 3 related beacons. Antenna assemblies: this radio "
        + "03000000000000000000000000000011, other end 04000000000000000000000000000022. "
        + "Calibration ID: 22222222222222222222222222222222.", window.EntryDetails,
        StringComparison.Ordinal);
  }

  [Fact]
  public void Import_refuses_damaged_foreign_unchecked_and_older_banks_and_saves_a_good_one() {
    var bench = new CalibrationWindowBench();
    Assert.True(bench.Settled());
    NvModemCalibrationViewModel window = bench.Window;
    string directory = Directory.CreateTempSubdirectory("calibration-").FullName;
    string Write(string name, byte[] record, bool damage = false) {
      byte[] digest = Nv5CalibrationBank.ResourceDigest(record);
      if (damage) {
        digest[0] ^= 1;
      }
      string path = Path.Combine(directory, name);
      File.WriteAllText(path, new JsonObject {
        ["format"] = "nv5-calibration-bank",
        ["version"] = 1,
        ["modem"] = new JsonObject { ["uid"] = "aa" },
        ["read"] = new JsonObject { ["digest"] = Nv5CalibrationBankTests.Hex(digest) },
        ["record"] = Nv5CalibrationBankTests.Hex(record),
      }.ToJsonString());
      return path;
    }
    void Refused(string path, string text) {
      Assert.False(window.ImportBank(path).GetAwaiter().GetResult());
      Assert.Contains(text, window.Status, StringComparison.Ordinal);
      Assert.True(window.StatusProblem);
    }
    try {
      Refused(Write("damaged.json", Nv5CalibrationTestData.Radiated, damage: true),
          "is damaged: its record does not match its digest");
      byte[] foreign = Nv5CalibrationTestData.Radiated;
      foreign[128] = 0x44;
      Nv5CalibrationBankTests.Reseal(foreign);
      Refused(Write("foreign.json", foreign), "The modem would refuse the file's bank: its radios "
          + "belong to another modem (the file names UID aa).");
      Refused(Write("unchecked.json", Nv5CalibrationTestData.Synthetic),
          "it holds a correction that is unchecked or synthetic");
      byte[] older = Nv5CalibrationTestData.Radiated;
      older[256 + 4] = 1;
      Nv5CalibrationBankTests.Reseal(older);
      Refused(Write("older.json", older), "it was made for ranging semantics 1");
      string other = Path.Combine(directory, "other.json");
      File.WriteAllText(other, "{\"format\":\"something else\",\"version\":1}");
      Refused(other, "is not a calibration bank file");
      string garbage = Path.Combine(directory, "garbage.json");
      File.WriteAllText(garbage, "not json");
      Refused(garbage, "is not a calibration bank file");
      Assert.Empty(bench.Questions);
      Assert.Equal(0, bench.Modem.Begins);

      Assert.True(window.ImportBank(Write("good.json", Nv5CalibrationTestData.Radiated))
          .GetAwaiter().GetResult());
      Assert.Contains("with the file's bank of 1 correction", Assert.Single(bench.Questions),
          StringComparison.Ordinal);
      Assert.True(bench.Pump(() => bench.Modem.RestartRequired));
      bench.RestartModem();
      Assert.True(bench.Settled());
      Assert.Equal(Outcome.Saved, window.Session.LastOutcome);
      // The file's bank, sealed as the next generation and revision of the one it replaced.
      Assert.Equal(Nv5CalibrationBank.Rebase(Nv5CalibrationTestData.Radiated, 5, 5).Record,
          bench.Modem.Committed);
      Assert.Equal("Bank: 1 correction stored, revision 5, generation 5; the modem runs it.",
          window.BankState);

      // A bare record imports as well.
      string bare = Path.Combine(directory, "bank.bin");
      File.WriteAllBytes(bare, Nv5CalibrationTestData.TwoRadios);
      Assert.True(window.ImportBank(bare).GetAwaiter().GetResult());
      Assert.True(bench.Pump(() => bench.Modem.RestartRequired));
      bench.RestartModem();
      Assert.True(bench.Settled());
      Assert.Equal(Nv5CalibrationBank.Rebase(Nv5CalibrationTestData.TwoRadios, 6, 6).Record,
          bench.Modem.Committed);
    } finally {
      Directory.Delete(directory, recursive: true);
    }
  }

  [Fact]
  public void A_stored_bank_the_modem_refuses_or_cannot_read_is_shown_as_such() {
    var bench = new CalibrationWindowBench(modem => modem.Committed = modem.Active =
        Nv5CalibrationBank.Rebase(Nv5CalibrationTestData.Synthetic, 4, 4).Record);
    Assert.True(bench.Settled());
    Assert.Contains("The modem refuses this whole bank: it holds a correction that is unchecked "
        + "or synthetic. None of it applies; ranges stay raw.", bench.Window.BankDetails,
        StringComparison.Ordinal);
    Assert.True(bench.Window.BankDetailsProblem);
    // It can still be cleared, or replaced by an import.
    Assert.True(bench.Window.CanClear && bench.Window.CanImport);

    byte[] damaged = Nv5CalibrationBank.EncodeEmpty(4, 4);
    damaged[2000] = 1;
    bench = new CalibrationWindowBench(modem => modem.Committed = modem.Active = damaged);
    Assert.True(bench.Settled());
    Assert.Contains("The stored bank is not valid: its envelope or integrity digest is damaged.",
        bench.Window.BankDetails, StringComparison.Ordinal);
    Assert.True(bench.Window.BankDetailsProblem);

    byte[] newer = Nv5CalibrationBank.EncodeEmpty(4, 4);
    newer[6] = 2;
    Nv5CalibrationBankTests.Reseal(newer);
    bench = new CalibrationWindowBench(modem => modem.Committed = modem.Active = newer);
    Assert.True(bench.Settled());
    Assert.Contains("has a version this application cannot read", bench.Window.BankDetails,
        StringComparison.Ordinal);
    Assert.False(bench.Window.BankDetailsProblem);
    Assert.Empty(bench.Window.Entries);
  }

  [Fact]
  public void Closing_during_a_save_that_fails_keeps_the_outcome_in_view() {
    var bench = new CalibrationWindowBench();
    bench.Modem.DropCommitReply = true;
    bench.Modem.ApplyDroppedCommit = false;
    Assert.True(bench.Settled());
    Assert.True(bench.Window.ClearBank().GetAwaiter().GetResult());
    Assert.True(bench.Pump(() => bench.Modem.Commits >= 1));
    Assert.False(bench.Window.TryClose());
    Assert.False(bench.Closed);
    bench.RestartModem();
    Assert.True(bench.Settled());
    Assert.Equal(Outcome.NotSaved, bench.Window.Session.LastOutcome);
    Assert.False(bench.Closed);
    Assert.StartsWith("The window stayed open", bench.Window.Status, StringComparison.Ordinal);
    Assert.True(bench.Window.StatusProblem);
    Assert.True(bench.Window.CanClose);
  }

  [Fact]
  public void Closing_before_the_commit_aborts_the_save_on_the_modem_then_closes() {
    var bench = new CalibrationWindowBench();
    Assert.True(bench.Settled());
    bool closedAtClose = true;
    string statusAtClose = "";
    // Close while a SET waits for its reply: the abort follows that reply, then the window goes.
    bench.BeforeAnswer = () => {
      if (bench.Modem.Sets != 10) {
        return;
      }
      bench.BeforeAnswer = null;
      Assert.False(bench.Window.TryClose());
      closedAtClose = bench.Closed;
      statusAtClose = bench.Window.Status;
    };
    Assert.True(bench.Window.ClearBank().GetAwaiter().GetResult());
    Assert.True(bench.Pump(() => bench.Closed));
    Assert.False(closedAtClose);
    Assert.Contains("Stopping the save", statusAtClose, StringComparison.Ordinal);
    // The modem was told, so its writer is free now rather than when its lease runs out.
    Assert.Equal(1, bench.Modem.Aborts);
    Assert.Equal(0, bench.Modem.Commits);
    Assert.Equal(Outcome.NotSaved, bench.Window.Session.LastOutcome);
    Assert.Equal(Nv5CalibrationBank.EncodeEmpty(4, 4), bench.Modem.Committed);
    Assert.True(bench.Window.TryClose());
  }

  [Fact]
  public void A_read_ends_at_once_when_the_window_closes() {
    var bench = new CalibrationWindowBench();
    Assert.True(bench.Pump(() => bench.Modem.Reads == 20));
    Assert.False(bench.Window.CanExport);
    Assert.Equal("The modem is being read.", bench.Window.Hint);
    Assert.True(bench.Window.TryClose());
    // The modem's single read session is ended rather than left to its lease.
    Assert.True(bench.Pump(() => bench.Modem.ReadToken == 0, steps: 50));
    Assert.Equal(1, bench.Modem.ReadEnds);
  }

  [AvaloniaTheory]
  [InlineData(900, 520)]
  [InlineData(1100, 660)]
  public void The_calibration_window_fits_its_minimum_size(double width, double height) {
    var bench = new CalibrationWindowBench(modem => modem.Committed = modem.Active =
        Nv5CalibrationBank.Rebase(Nv5CalibrationTestData.TwoRadios, 4, 6).Record);
    Assert.True(bench.Settled());
    var window = new NvModemCalibrationWindow {
      DataContext = bench.Window, Width = width, Height = height,
    };
    try {
      Assert.Equal(900, window.MinWidth);
      Assert.Equal(520, window.MinHeight);
      window.Show();
      Dispatcher.UIThread.RunJobs();
      List<string> problems = [];
      LayoutOverflowTests.CollectGridProblems(window, problems);
      LayoutOverflowTests.CollectCollapsedInputs(window, problems);
      NvModemTests.CollectButtonsPastTheEdge(window, window, problems);
      Assert.True(problems.Count == 0, LayoutOverflowTests.Report(problems, width));
      // Every column of the corrections stays inside the window.
      DataGrid grid = window.FindControl<DataGrid>("CalibrationEntries")!;
      Assert.True(grid.Columns.Sum(column => column.ActualWidth) <= grid.Bounds.Width + 1,
          $"{grid.Columns.Sum(column => column.ActualWidth)} > {grid.Bounds.Width}");
      // Saving restarts the modem, so no button is the default one.
      Assert.All(window.GetVisualDescendants().OfType<Button>(),
          button => Assert.False(button.IsDefault, button.Content?.ToString()));
    } finally {
      window.Close();
    }
  }
}

/// <summary>A calibration window served by a fake modem, one request at a time, answering its
/// confirmations as told.</summary>
internal sealed class CalibrationWindowBench {
  private readonly Queue<Nv5ConfigurationFrame> _queue = new();
  private uint _now = 1000;

  internal CalibrationWindowBench(Action<Nv5FakeCalibrationModem>? setup = null) {
    Modem = new Nv5FakeCalibrationModem();
    setup?.Invoke(Modem);
    Window = new NvModemCalibrationViewModel(Modem.Peer, "Modem 1 · 10:11", () => _now, 255,
        190) {
      Confirm = question => {
        Questions.Add(question);
        return Task.FromResult(Yes);
      },
    };
    Window.SendFrame += (frame, _) => _queue.Enqueue(frame);
    Window.CloseRequested += () => Closed = true;
    Window.Observe(Modem.Peer, Uptime);
    Window.ReadBank();
  }

  internal Nv5FakeCalibrationModem Modem { get; }
  internal NvModemCalibrationViewModel Window { get; }
  internal List<string> Questions { get; } = [];
  internal bool Yes { get; set; } = true;
  internal bool Closed { get; private set; }
  internal uint Uptime { get; private set; } = 100000;

  /// <summary>Called before each request is answered.</summary>
  internal Action? BeforeAnswer { get; set; }

  /// <summary>The window has read the bank, or what followed has ended.</summary>
  internal bool Settled() => Pump(() => !Window.Session.Busy
      && Window.Session.LastOutcome != Outcome.None);

  internal bool Pump(Func<bool> done, int steps = 200000) {
    for (int step = 0; step < steps && !done(); step++) {
      if (_queue.TryDequeue(out Nv5ConfigurationFrame? frame)) {
        BeforeAnswer?.Invoke();
        foreach (MAVLink.MAVLinkMessage reply in Modem.Answer(frame)) {
          Window.Receive(reply, Modem.Peer.Route);
        }
        continue;
      }
      _now += 20;
      Window.Service();
    }
    return done();
  }

  internal void RestartModem() {
    Modem.Restart();
    Modem.Peer = Modem.Peer with { TransportEpoch = Modem.Peer.TransportEpoch + 1 };
    Uptime = 50;
    Window.Observe(Modem.Peer, Uptime);
  }
}
