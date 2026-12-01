using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using MissionPlanner.Services;
using Xunit;

namespace MissionPlanner.Tests;

/// <summary>The calibration bank codec against records the modem firmware's own tool wrote, and,
/// when that tool is given, against the tool itself.</summary>
public class Nv5CalibrationBankTests {
  /// <summary>The 18-byte uid2 of the fixture modem: its MCU UID, then the rest of the
  /// passport UID.</summary>
  internal static byte[] FixtureDevice => [.. Nv5CalibrationTestData.FixtureUid, 1, 2, 3, 4, 5, 6];

  [Fact]
  public void Firmware_records_decode_to_what_the_firmware_reported_and_encode_back_exactly() {
    byte[] record = Nv5CalibrationTestData.Radiated;
    Assert.Equal(Nv5BankStatus.Ok, Nv5CalibrationBank.Decode(record, out Nv5CalibrationBank? bank));
    Assert.NotNull(bank);
    Assert.Equal((1u, 1ul), (bank.Generation, bank.Revision));
    Assert.Equal("a1" + new string('0', 62), Hex(bank.ArtifactDigest));
    Nv5BankRadio radio = Assert.Single(bank.Radios);
    Assert.Equal(Nv5CalibrationTestData.FixtureUid, radio.Uid);
    Assert.Equal((byte)1, radio.Channel);
    Assert.Equal("2TRX.J3", radio.PathText);
    Assert.Equal("03000000000000000000000000000011", Hex(radio.Assembly));
    Nv5BankProfile profile = Assert.Single(bank.Profiles);
    Assert.True(profile.Manager);
    Assert.Equal((1000000u, (byte)8, (byte)15, (byte)3, false),
        (profile.BandwidthHz, profile.SpreadingFactor, profile.ResponseSymbols, profile.Exchanges,
            profile.Extended));
    Assert.Equal(new uint[] { 868000000, 868125000, 868250000 }, profile.CarriersHz.Take(3));
    Assert.All(profile.CarriersHz.Skip(3), carrier => Assert.Equal(0u, carrier));
    Assert.Equal((201476u, 0u, (sbyte)-9, 2u), (profile.Pram, profile.RequestedDelay,
        profile.PowerDbm, profile.Semantics));
    Assert.Equal(((byte)0, (byte)4), (profile.PersistentPolicy, profile.MaximumGroup));
    Nv5BankEntry entry = Assert.Single(bank.Entries);
    Assert.Equal(((byte)1, (byte)3, true), (entry.Scope, entry.Evidence, entry.Checked));
    Assert.Equal("300ce7c9857c1f19f82d37501b62c9afe68ab9253defdd242e72f19f6b6fc7fa",
        Hex(entry.KeyDigest));
    Assert.Equal("0a00000000000000000000000000000b", Hex(entry.CalibrationId));
    Assert.Equal(Nv5CalibrationTestData.PeerUid, entry.PeerUid);
    Assert.Equal(("2TRX.J3", (byte)1, false), (entry.PeerPathText, entry.PeerChannel,
        entry.PeerManager));
    Assert.Equal("04000000000000000000000000000022", Hex(entry.PeerAssembly));
    Assert.Equal((-1.25, 0.04, 0.09), (entry.OffsetMetres, entry.IndependentVariance,
        entry.PersistentVariance));
    Assert.Equal((0.1, 1000.0, 50000ul, (short)-100, (short)-10), (entry.MinimumMetres,
        entry.MaximumMetres, entry.MaximumSpanMicros, entry.MinimumRssiDbm, entry.MaximumRssiDbm));
    Assert.Equal(Nv5BankStatus.Ok, bank.Encode(out byte[] encoded));
    Assert.Equal(record, encoded);

    record = Nv5CalibrationTestData.TwoRadios;
    Assert.Equal(Nv5BankStatus.Ok, Nv5CalibrationBank.Decode(record, out bank));
    Assert.NotNull(bank);
    Assert.Equal((uint.MaxValue - 1, ulong.MaxValue - 1), (bank.Generation, bank.Revision));
    Assert.Equal(new[] { ((byte)1, "2TRX.J3"), ((byte)2, "HF-a.b") },
        bank.Radios.Select(row => (row.Channel, row.PathText)));
    // Only the radio that a whole-assembly entry uses keeps its assembly ID.
    Assert.Equal(new string('0', 32), Hex(bank.Radios[0].Assembly));
    Assert.Equal("03000000000000000000000000000011", Hex(bank.Radios[1].Assembly));
    Nv5BankProfile answering = bank.Profiles[1];
    Assert.Equal(((byte)1, false, (byte)2, (byte)3), (answering.Radio, answering.Manager,
        answering.PersistentPolicy, answering.MaximumGroup));
    Assert.Equal((500000u, (byte)10, true, (byte)63, (byte)29), (answering.BandwidthHz,
        answering.SpreadingFactor, answering.Extended, answering.ResponseSymbols,
        answering.Exchanges));
    Assert.Equal(Enumerable.Range(0, 29).Select(i => 2400000000u + (uint)i * 1000000u),
        answering.CarriersHz);
    Assert.Equal((201477u, 9u, (sbyte)-3), (answering.Pram, answering.RequestedDelay,
        answering.PowerDbm));
    Assert.Equal(((byte)1, (byte)2), (bank.Profiles[0].PersistentPolicy,
        bank.Profiles[0].MaximumGroup));
    Assert.Equal("9394ae486806ab371aae3635dd4562fa43bb37c03f7e2524a16ce3346c47e6b9",
        Hex(bank.Entries[0].KeyDigest));
    Assert.Equal(((byte)0, (byte)2, 0.5, 0.0025, 0.0), (bank.Entries[0].Scope,
        bank.Entries[0].Evidence, bank.Entries[0].OffsetMetres,
        bank.Entries[0].IndependentVariance, bank.Entries[0].PersistentVariance));
    Assert.Equal(((short)-120, (short)30, 1ul), (bank.Entries[0].MinimumRssiDbm,
        bank.Entries[0].MaximumRssiDbm, bank.Entries[0].MaximumSpanMicros));
    Nv5BankEntry measuring = bank.Entries[1];
    Assert.Equal("8482ff1c348ac2b34a5479489caf6a239b74e63c982d9b45f1a1f5b6dfae13a3",
        Hex(measuring.KeyDigest));
    Assert.Equal(("RF/HF_2.4", (byte)2, true, (sbyte)14, 77u, 5u), (measuring.PeerPathText,
        measuring.PeerChannel, measuring.PeerManager, measuring.PeerPowerDbm, measuring.PeerPram,
        measuring.PeerRequestedDelay));
    Assert.Equal((-0.000001, 1e-9, 2.25), (measuring.OffsetMetres, measuring.IndependentVariance,
        measuring.PersistentVariance));
    Assert.Equal((3.5, 3.5, ulong.MaxValue), (measuring.MinimumMetres, measuring.MaximumMetres,
        measuring.MaximumSpanMicros));
    Assert.Equal(Nv5BankStatus.Ok, bank.Encode(out encoded));
    Assert.Equal(record, encoded);

    Assert.Equal(Nv5BankStatus.Ok, Nv5CalibrationBank.Decode(Nv5CalibrationTestData.Synthetic,
        out bank));
    Assert.Equal(((byte)1, false), (bank!.Entries[0].Evidence, bank.Entries[0].Checked));
    Assert.Equal(Nv5BankStatus.Ok, bank.Encode(out encoded));
    Assert.Equal(Nv5CalibrationTestData.Synthetic, encoded);

    Assert.Equal(Nv5CalibrationTestData.Empty, Nv5CalibrationBank.EncodeEmpty(7, 9));
    Assert.Equal(Nv5BankStatus.Ok, Nv5CalibrationBank.Decode(Nv5CalibrationTestData.Empty,
        out bank));
    Assert.Equal((7u, 9ul, 0, 0, 0), (bank!.Generation, bank.Revision, bank.Radios.Count,
        bank.Profiles.Count, bank.Entries.Count));
  }

  [Fact]
  public void A_bank_is_sealed_again_under_the_next_generation_and_revision_only() {
    (byte[] record, string problem) = Nv5CalibrationBank.Rebase(Nv5CalibrationTestData.TwoRadios,
        12, 34);
    Assert.Equal("", problem);
    Assert.Equal(Nv5BankStatus.Ok, Nv5CalibrationBank.Decode(record, out Nv5CalibrationBank? bank));
    Assert.Equal((12u, 34ul), (bank!.Generation, bank.Revision));
    // Apart from the counters and the digest over them, every byte stays as it was.
    byte[] original = Nv5CalibrationTestData.TwoRadios;
    Assert.Equal(original.AsSpan(56).ToArray(), record.AsSpan(56).ToArray());
    Assert.Equal(original.AsSpan(0, 12).ToArray(), record.AsSpan(0, 12).ToArray());

    (record, problem) = Nv5CalibrationBank.Rebase(Nv5CalibrationTestData.Empty, 8, 10);
    Assert.Equal("", problem);
    Assert.Equal(Nv5CalibrationBank.EncodeEmpty(8, 10), record);
    byte[] damaged = Nv5CalibrationTestData.Radiated;
    damaged[700] ^= 1;
    (record, problem) = Nv5CalibrationBank.Rebase(damaged, 2, 2);
    Assert.Empty(record);
    Assert.Equal("The bank cannot be re-sealed: its envelope or integrity digest is damaged.",
        problem);
    (record, problem) = Nv5CalibrationBank.Rebase([1, 2], 2, 2);
    Assert.Empty(record);
    Assert.Equal("The bank is not 2048 bytes long.", problem);
    // A nonempty bank needs nonzero counters, as the modem's next ones always are.
    (record, problem) = Nv5CalibrationBank.Rebase(Nv5CalibrationTestData.Radiated, 0, 5);
    Assert.Empty(record);
    Assert.Equal("The bank cannot be re-sealed: its contents are inconsistent or not canonical.",
        problem);
  }

  [Fact]
  public void Inspection_and_refusal_say_what_the_modem_would_do_with_a_bank() {
    byte[] other = [.. Enumerable.Repeat((byte)0x77, 18)];
    Nv5CalibrationBankView view = Nv5CalibrationBank.Inspect(Nv5CalibrationTestData.Radiated,
        FixtureDevice);
    Assert.Equal((Nv5CalibrationBankView.Kind.Valid, true, ""), (view.Status,
        view.BelongsToDevice, view.Problem));
    Assert.Equal("", Nv5CalibrationBank.Refusal(Nv5CalibrationTestData.Radiated, FixtureDevice));
    Assert.False(Nv5CalibrationBank.Inspect(Nv5CalibrationTestData.Radiated, other)
        .BelongsToDevice);
    Assert.Equal("its radios belong to another modem",
        Nv5CalibrationBank.Refusal(Nv5CalibrationTestData.Radiated, other));
    Assert.Equal("it holds a correction that is unchecked or synthetic",
        Nv5CalibrationBank.Refusal(Nv5CalibrationTestData.Synthetic, FixtureDevice));
    Assert.Equal(Nv5CalibrationBankView.Kind.Valid,
        Nv5CalibrationBank.Inspect(Nv5CalibrationTestData.Synthetic, FixtureDevice).Status);
    // An empty bank belongs to every modem and holds nothing to refuse.
    view = Nv5CalibrationBank.Inspect(Nv5CalibrationTestData.Empty, other);
    Assert.Equal((Nv5CalibrationBankView.Kind.Empty, true), (view.Status, view.BelongsToDevice));
    Assert.Equal("", Nv5CalibrationBank.Refusal(Nv5CalibrationTestData.Empty, other));

    byte[] damaged = Nv5CalibrationTestData.Radiated;
    damaged[1000] ^= 0x10;
    view = Nv5CalibrationBank.Inspect(damaged, FixtureDevice);
    Assert.Equal((Nv5CalibrationBankView.Kind.Invalid,
        "its envelope or integrity digest is damaged"), (view.Status, view.Problem));
    Assert.Equal("its envelope or integrity digest is damaged",
        Nv5CalibrationBank.Refusal(damaged, FixtureDevice));
    // A newer envelope is not called damaged: newer firmware may read it.
    byte[] newer = Nv5CalibrationTestData.Radiated;
    newer[4] = 2;
    view = Nv5CalibrationBank.Inspect(newer, FixtureDevice);
    Assert.Equal((Nv5CalibrationBankView.Kind.UnsupportedPayload,
        "its envelope version is unknown"), (view.Status, view.Problem));
    byte[] payload = Nv5CalibrationTestData.Radiated;
    payload[6] = 2;
    Reseal(payload);
    view = Nv5CalibrationBank.Inspect(payload, FixtureDevice);
    Assert.Equal((Nv5CalibrationBankView.Kind.UnsupportedPayload,
        "its payload version is not one this application reads"), (view.Status, view.Problem));
    Assert.Equal("its payload version is not one this application reads",
        Nv5CalibrationBank.Refusal(payload, FixtureDevice));
    // A bank made for the earlier ranging semantics says so rather than being called damaged.
    byte[] earlier = Nv5CalibrationTestData.Radiated;
    earlier[256 + 4] = 1;
    Reseal(earlier);
    const string Earlier = "it was made for ranging semantics 1, and this firmware needs 2: "
        + "calibrate again with current firmware";
    Assert.Equal((Nv5CalibrationBankView.Kind.Invalid, Earlier),
        (Nv5CalibrationBank.Inspect(earlier, FixtureDevice).Status,
            Nv5CalibrationBank.Inspect(earlier, FixtureDevice).Problem));
    Assert.Equal(Earlier, Nv5CalibrationBank.Refusal(earlier, FixtureDevice));
    Assert.Equal((Nv5CalibrationBankView.Kind.Invalid, "it is not a 2048-byte bank"),
        (Nv5CalibrationBank.Inspect([0], FixtureDevice).Status,
            Nv5CalibrationBank.Inspect([0], FixtureDevice).Problem));
  }

  /// <summary>Changes to a bank of one radio, profile and entry (false) or of two of each
  /// (true).</summary>
  public static TheoryData<string, bool, int, byte> Respellings => new() {
    { "a reserved header byte", false, 91, 1 },
    { "a reserved tail byte", true, 2000, 1 },
    { "padding after a radio's slot", true, 128 + 13, 1 },
    { "the assembly ID of a radio no whole-assembly entry uses", true, 128 + 48, 1 },
    { "a carrier past the profile's exchanges", true, 256 + 32 + 4 * 3, 1 },
    { "an extended flag other than 0 or 1", true, 256 + 23, 2 },
    { "padding after a profile's maximum group", true, 256 + 29, 1 },
    { "an unused radio row", false, 128 + 64 + 5, 1 },
    { "an unused profile row", false, 256 + 160 + 5, 1 },
    { "an unused entry row", false, 576 + 176 + 5, 1 },
    { "a checked flag other than 0 or 1", true, 576 + 3, 2 },
    { "the padding byte of an entry", true, 576 + 7, 1 },
    { "a radio count past two", false, 88, 3 },
    { "an entry count past eight", false, 90, 9 },
    { "an entry of a profile that does not exist", false, 576, 1 },
    { "a radio slot other than 1 or 2", true, 128 + 12, 3 },
    { "an invalid persistent policy", true, 256 + 27, 3 },
    { "a maximum group past four", true, 256 + 28, 5 },
    { "an unsupported bandwidth", true, 256 + 8, 1 },
    { "a path with a forbidden character", true, 128 + 16, (byte)' ' },
    { "two radios of different modems", true, 128 + 64, 0x44 },
  };

  /// <summary>Each alternative spelling of a valid bank, sealed as intact, is refused: a record
  /// has exactly one valid encoding.</summary>
  [Theory]
  [MemberData(nameof(Respellings))]
  public void Only_the_one_canonical_spelling_of_a_bank_is_accepted(string change, bool twoRadios,
      int offset, byte value) {
    byte[] record = twoRadios ? Nv5CalibrationTestData.TwoRadios : Nv5CalibrationTestData.Radiated;
    Assert.NotEqual(value, record[offset]);
    record[offset] = value;
    Reseal(record);
    Assert.True(Nv5CalibrationBank.ValidateEnvelope(record) == Nv5BankStatus.Ok, change);
    Assert.Equal(Nv5BankStatus.InvalidBank, Nv5CalibrationBank.Decode(record, out _));
    Assert.Equal(Nv5BankStatus.InvalidBank,
        Nv5CalibrationBank.InspectPayload(record, Nv5CalibrationTestData.FixtureUid));
  }

  [Fact]
  public void Numbers_have_one_spelling_and_must_be_finite() {
    // The synthetic bank's offset is zero: its negative spelling is refused.
    byte[] record = Nv5CalibrationTestData.Synthetic;
    record[576 + 108 + 7] = 0x80;
    Reseal(record);
    Assert.Equal(Nv5BankStatus.InvalidBank, Nv5CalibrationBank.Decode(record, out _));
    foreach (double value in (double[])[double.NaN, double.PositiveInfinity, -0.5]) {
      record = Nv5CalibrationTestData.Radiated;
      // The independent variance: finite and not negative.
      BitConverter.GetBytes(value).CopyTo(record, 576 + 116);
      Reseal(record);
      Assert.Equal(Nv5BankStatus.InvalidBank, Nv5CalibrationBank.Decode(record, out _));
    }
    record = Nv5CalibrationTestData.Radiated;
    // A domain whose upper end lies below its lower end.
    BitConverter.GetBytes(0.05).CopyTo(record, 576 + 140);
    Reseal(record);
    Assert.Equal(Nv5BankStatus.InvalidBank, Nv5CalibrationBank.Decode(record, out _));
  }

  [Fact]
  public void The_resource_digest_covers_its_domain_and_the_exact_record() {
    byte[] record = Nv5CalibrationTestData.Radiated;
    byte[] expected = SHA256.HashData([.. "NV5.CALBANK"u8, 0, 1, .. record]);
    Assert.Equal(expected, Nv5CalibrationBank.ResourceDigest(record));
    Assert.NotEqual(expected, Nv5CalibrationBank.ResourceDigest(Nv5CalibrationTestData.Empty));
    // It differs from the record's own integrity digest.
    Assert.NotEqual(record.AsSpan(24, 32).ToArray(), expected);
  }

  /// <summary>
  /// With the firmware's bank tool given in MP_NV5_CALIBRATION_BANK_HOST, every record here and
  /// thousands of altered ones decode to the same status in both codecs, and those the firmware
  /// accepts decode to the same counters and keys.
  /// </summary>
  [Fact]
  public void Firmware_bank_tool_decodes_every_record_as_this_codec_does() {
    string? tool = Environment.GetEnvironmentVariable("MP_NV5_CALIBRATION_BANK_HOST");
    if (string.IsNullOrEmpty(tool)) {
      return;
    }
    var random = new Random(20261201);
    var records = new List<byte[]> {
      Nv5CalibrationTestData.Radiated, Nv5CalibrationTestData.TwoRadios,
      Nv5CalibrationTestData.Synthetic, Nv5CalibrationTestData.Empty,
      Nv5CalibrationBank.EncodeEmpty(uint.MaxValue, ulong.MaxValue),
    };
    byte[][] sources = [.. records];
    for (int i = 0; i < 1500; i++) {
      byte[] record = (byte[])sources[random.Next(sources.Length)].Clone();
      int changes = 1 + random.Next(3);
      for (int change = 0; change < changes; change++) {
        // Mostly the payload, sometimes the header, rarely anywhere at all.
        int offset = random.Next(10) switch {
          < 7 => 88 + random.Next(1984 - 88),
          < 9 => random.Next(128),
          _ => random.Next(2048),
        };
        record[offset] = random.Next(3) switch {
          0 => 0,
          1 => (byte)(record[offset] ^ (1 << random.Next(8))),
          _ => (byte)random.Next(256),
        };
      }
      // Most are sealed as intact, so the payload rules decide; some keep a broken seal.
      if (random.Next(5) != 0) {
        Reseal(record);
      }
      records.Add(record);
    }
    int accepted = 0;
    foreach (byte[] record in records) {
      Nv5BankStatus status = Nv5CalibrationBank.Decode(record, out Nv5CalibrationBank? bank);
      JsonElement firmware = DecodeWithTool(tool, record);
      Assert.Equal(firmware.GetProperty("status").GetInt32(), (int)status);
      if (status != Nv5BankStatus.Ok) {
        continue;
      }
      accepted++;
      Assert.Equal(firmware.GetProperty("generation").GetUInt32(), bank!.Generation);
      Assert.Equal(ulong.Parse(firmware.GetProperty("revision").GetString()!,
          System.Globalization.CultureInfo.InvariantCulture), bank.Revision);
      JsonElement[] entries = [.. firmware.GetProperty("entries").EnumerateArray()];
      Assert.Equal(entries.Length, bank.Entries.Count);
      for (int i = 0; i < entries.Length; i++) {
        Assert.Equal(entries[i].GetProperty("key_sha256").GetString(),
            Hex(bank.Entries[i].KeyDigest));
        Assert.Equal(entries[i].GetProperty("offset_m").GetDouble(),
            bank.Entries[i].OffsetMetres);
        Assert.Equal(entries[i].GetProperty("checked").GetBoolean(), bank.Entries[i].Checked);
      }
      Assert.Equal(Nv5BankStatus.Ok, bank.Encode(out byte[] encoded));
      Assert.Equal(record, encoded);
    }
    // The altered records reach the payload rules, not only the seal.
    Assert.True(accepted > 5, $"only {accepted} records decoded");
  }

  internal static string Hex(byte[] bytes) => Convert.ToHexString(bytes).ToLowerInvariant();

  /// <summary>Writes the record's own integrity digest, so only its payload rules decide.</summary>
  internal static void Reseal(byte[] record) {
    byte[] copy = (byte[])record.Clone();
    Array.Clear(copy, 24, 32);
    SHA256.HashData(copy).CopyTo(record, 24);
  }

  private static JsonElement DecodeWithTool(string tool, byte[] record) {
    string hex = Hex(record);
    string request = string.Join(' ', ["NV5CALBANK", "1", "decode", "BANK_HEX",
        .. Enumerable.Range(0, 64).Select(i => hex.Substring(i * 64, 64)), "END"]);
    using var process = Process.Start(new ProcessStartInfo(tool) {
      RedirectStandardInput = true,
      RedirectStandardOutput = true,
      UseShellExecute = false,
    })!;
    process.StandardInput.Write(request);
    process.StandardInput.Close();
    string output = process.StandardOutput.ReadToEnd();
    Assert.True(process.WaitForExit(10_000));
    Assert.Equal(0, process.ExitCode);
    return JsonDocument.Parse(output).RootElement.Clone();
  }
}
