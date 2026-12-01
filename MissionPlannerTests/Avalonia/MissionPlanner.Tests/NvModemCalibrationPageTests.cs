using MissionPlanner.Services;
using MissionPlanner.ViewModels.Setup;
using Outcome = MissionPlanner.Services.Nv5CalibrationBankSession.Outcome;

namespace MissionPlanner.Tests;

// The Calibration… line of the NV Modem page and the window it opens.
public partial class NvModemTests {
  private const ulong CalibrationCapable = NvModemCapabilities.MavlinkParameters
      | NvModemCapabilities.ConfigurationTransactions
      | NvModemCapabilities.CalibrationTransactions;

  [Theory]
  [InlineData(4)]
  [InlineData(5)]
  public void Calibration_is_offered_only_for_transaction_capable_modems(byte generation) {
    using var bench = new DistancePageBench();
    bench.Passport(bench.A, NativePassport(generation, NvModemCapabilities.MavlinkParameters,
        uidSeed: 0x40));
    bench.Pump(() => false, steps: 200);
    Assert.False(bench.ViewModel.CanConfigureCalibration);
    Assert.Equal("", bench.ViewModel.CalibrationHint);
    Assert.Null(bench.ViewModel.OpenCalibration());
  }

  [Fact]
  public void A_modem_without_a_calibration_bank_says_that_distance_and_lps_need_none() {
    using var bench = new DistancePageBench();
    bench.Passport(bench.A, NativePassport(uidSeed: 0x40));
    Assert.True(bench.Pump(() => bench.ViewModel.NativeSettings.Ready));
    Assert.False(bench.ViewModel.CanConfigureCalibration);
    Assert.Equal("This modem's firmware has no calibration bank. Distance and LPS work without one.",
        bench.ViewModel.CalibrationHint);
    Assert.Null(bench.ViewModel.OpenCalibration());
    // Pair and LPS setup do not depend on it.
    bench.Passport(bench.B, NativePassport(uidSeed: 0x60));
    Assert.True(bench.Pump(() => bench.ViewModel.CanConfigureDistancePair));
  }

  [Fact]
  public void The_calibration_window_reads_and_saves_through_the_page_and_holds_it() {
    using var bench = new DistancePageBench { CalibrationA = new Nv5FakeCalibrationModem() };
    bench.Passport(bench.A, NativePassport(capabilities: CalibrationCapable, uidSeed: 0x40));
    Assert.Equal("Available once this modem has been read.", bench.ViewModel.CalibrationHint);
    Assert.True(bench.Pump(() => bench.ViewModel.NativeSettings.Ready));
    Assert.True(bench.ViewModel.CanConfigureCalibration);
    Assert.Equal("Optional: inspect, import, export or clear this modem's ranging calibration. "
        + "Distance and LPS work without it.", bench.ViewModel.CalibrationHint);

    NvModemCalibrationViewModel? opened = bench.ViewModel.OpenCalibration();
    Assert.True(opened != null, bench.ViewModel.Status);
    NvModemCalibrationViewModel calibration = opened!;
    Assert.Same(calibration, bench.ViewModel.Calibration);
    Assert.Equal("Ranging calibration · Modem 1 · 10:11", calibration.Title);
    Assert.False(calibration.LpsRover);
    // The page's own controls and the other windows wait while the window owns the modem.
    Assert.False(bench.ViewModel.CanSwitchDevice);
    Assert.False(bench.ViewModel.CanSaveNativeSettings);
    Assert.False(bench.ViewModel.CanEdit);
    Assert.False(bench.ViewModel.CanConfigureCalibration);
    Assert.False(bench.ViewModel.CanConfigureDistancePair);
    Assert.False(bench.ViewModel.CanConfigureLpsField);
    Assert.Equal("The calibration window is open.", bench.ViewModel.CalibrationHint);
    Assert.Equal("The calibration window is open.", bench.ViewModel.DistancePairHint);
    Assert.Equal("The calibration window is open.", bench.ViewModel.LpsFieldHint);
    Assert.Null(bench.ViewModel.OpenDistancePair());
    Assert.Null(bench.ViewModel.OpenLpsField());
    Assert.Null(bench.ViewModel.OpenCalibration());

    // The bank is read on the modem's own link, from its own address.
    Assert.True(bench.Pump(() => calibration.Session.LastOutcome == Outcome.Read),
        calibration.Status);
    Assert.Equal("Bank: no calibration, so ranges are raw; revision 4, the modem runs it.",
        calibration.BankState);
    Assert.All(bench.Transport.Sent.Where(sent => sent.Packet is Nv5CalControlMessage
        or Nv5CalItemMessage), sent => {
          Assert.Same(bench.LinkA, sent.Link);
          Assert.Equal((10, 11), (sent.SystemId, sent.ComponentId));
        });

    // A clear restarts the modem; the window follows it through the page's passports.
    calibration.Confirm = _ => Task.FromResult(true);
    Assert.True(calibration.ClearBank().GetAwaiter().GetResult());
    Assert.True(bench.Pump(() => bench.CalibrationA.RestartRequired), calibration.Status);
    Assert.False(calibration.TryClose());
    bench.CalibrationA.Restart();
    bench.Passport(bench.A, NativePassport(capabilities: CalibrationCapable, timeBootMs: 50,
        uidSeed: 0x40));
    Assert.True(bench.Pump(() => !calibration.Session.Busy), calibration.Status);
    Assert.Equal(Outcome.Saved, calibration.Session.LastOutcome);
    Assert.Equal(Nv5CalibrationBank.EncodeEmpty(5, 5), bench.CalibrationA.Committed);

    Assert.True(calibration.TryClose());
    bench.ViewModel.CloseCalibration();
    Assert.Null(bench.ViewModel.Calibration);
    Assert.True(bench.ViewModel.CanSwitchDevice);
    Assert.True(bench.Pump(() => bench.ViewModel.CanConfigureCalibration));
  }

  [Fact]
  public void The_calibration_window_waits_for_the_lps_window_and_knows_an_lps_rover() {
    using var bench = new DistancePageBench { CalibrationA = new Nv5FakeCalibrationModem() };
    Nv5LpsTestData.AddLps(bench.A, Nv5LpsRoles.Rover, 0);
    bench.Passport(bench.A, NativePassport(capabilities: CalibrationCapable, uidSeed: 0x40));
    Assert.True(bench.Pump(() => bench.ViewModel.NativeSettings.Ready));
    Assert.NotNull(bench.ViewModel.OpenLpsField());
    Assert.False(bench.ViewModel.CanConfigureCalibration);
    Assert.Equal("The LPS field window is open.", bench.ViewModel.CalibrationHint);
    Assert.Null(bench.ViewModel.OpenCalibration());
    Assert.True(bench.ViewModel.LpsField!.TryClose());
    bench.ViewModel.CloseLpsField();
    Assert.True(bench.Pump(() => bench.ViewModel.CanConfigureCalibration));
    // An LPS rover saves its bank only with its flight controller disarmed; refusals say so.
    NvModemCalibrationViewModel? calibration = bench.ViewModel.OpenCalibration();
    Assert.NotNull(calibration);
    Assert.True(calibration.LpsRover);
    Assert.True(calibration.TryClose());
    bench.ViewModel.CloseCalibration();
  }
}
