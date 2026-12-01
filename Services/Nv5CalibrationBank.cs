using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace MissionPlanner.Services;

/// <summary>Why a calibration bank record cannot be used, numbered as the modem numbers it.</summary>
internal enum Nv5BankStatus : byte {
  Ok,
  InvalidEnvelope,
  UnsupportedEnvelope,
  UnsupportedPayload,
  InvalidBank,
  InvalidKey,
  InvalidModel,
  KeyMismatch,
}

/// <summary>Reference plane of a directed-pair correction.</summary>
internal enum Nv5CalibrationScope : byte {
  RfConnectorPair = 0,
  WholeAssembly = 1,
}

/// <summary>How a stored correction was measured.</summary>
internal enum Nv5CalibrationEvidence : byte {
  Synthetic = 1,
  Conducted = 2,
  Radiated = 3,
}

/// <summary>How a stored persistent variance relates to the field's surveyed beacon bias.</summary>
internal enum Nv5PersistentPolicy : byte {
  CoveredByField = 0,
  IndependentAdditional = 1,
  JointEnvelopeAdditional = 2,
}

/// <summary>One local radio of a bank: the modem's MCU UID, its slot, RF path and antenna
/// assembly.</summary>
internal sealed class Nv5BankRadio {
  internal byte[] Uid { get; set; } = new byte[12];
  internal byte[] Path { get; set; } = new byte[32];
  internal byte[] Assembly { get; set; } = new byte[16];
  internal byte Channel { get; set; }

  internal string PathText => Nv5CalibrationBank.Text(Path);
}

/// <summary>One radio profile of a bank, as the measuring or answering end.</summary>
internal sealed class Nv5BankProfile {
  internal uint[] CarriersHz { get; set; } = new uint[Nv5CalibrationBank.Slots];
  internal uint Semantics { get; set; } = Nv5CalibrationBank.SemanticsAbi;
  internal uint BandwidthHz { get; set; }
  internal uint Pram { get; set; }
  internal uint RequestedDelay { get; set; }
  internal ushort Model { get; set; } = Nv5CalibrationBank.ModelVersion;
  internal ushort Aggregation { get; set; } = Nv5CalibrationBank.AggregationVersion;
  internal byte Radio { get; set; }
  /// <summary>0 when the local radio measures (manager), 1 when it answers (responder).</summary>
  internal byte Role { get; set; }
  internal byte SpreadingFactor { get; set; }
  internal byte ResponseSymbols { get; set; }
  internal byte Exchanges { get; set; }
  internal sbyte PowerDbm { get; set; }
  internal bool Extended { get; set; }
  internal byte PersistentPolicy { get; set; }
  internal byte MaximumGroup { get; set; } = 4;

  internal bool Manager => Role == 0;
}

/// <summary>One directed-pair correction of a bank.</summary>
internal sealed class Nv5BankEntry {
  internal byte[] KeyDigest { get; set; } = new byte[32];
  internal byte[] PeerUid { get; set; } = new byte[12];
  internal byte[] PeerPath { get; set; } = new byte[32];
  internal byte[] PeerAssembly { get; set; } = new byte[16];
  internal byte[] CalibrationId { get; set; } = new byte[16];
  internal double OffsetMetres { get; set; }
  internal double IndependentVariance { get; set; }
  internal double PersistentVariance { get; set; }
  internal double MinimumMetres { get; set; }
  internal double MaximumMetres { get; set; }
  internal ulong MaximumSpanMicros { get; set; }
  internal short MinimumRssiDbm { get; set; }
  internal short MaximumRssiDbm { get; set; }
  internal uint PeerPram { get; set; }
  internal uint PeerRequestedDelay { get; set; }
  internal byte Profile { get; set; }
  internal byte PeerChannel { get; set; }
  internal sbyte PeerPowerDbm { get; set; }
  /// <summary>0 when the other end measures (manager), 1 when it answers (responder).</summary>
  internal byte PeerRole { get; set; } = 1;
  internal byte Scope { get; set; }
  internal byte Evidence { get; set; } = (byte)Nv5CalibrationEvidence.Synthetic;
  internal bool Checked { get; set; }

  internal string PeerPathText => Nv5CalibrationBank.Text(PeerPath);
  internal bool PeerManager => PeerRole == 0;
}

/// <summary>A bank record decoded for display; the modem alone decides what applies.</summary>
internal sealed class Nv5CalibrationBankView {
  internal enum Kind {
    /// <summary>An intact record that holds no calibration.</summary>
    Empty,
    /// <summary>An intact record whose entries could be decoded.</summary>
    Valid,
    /// <summary>An envelope or payload version this application cannot read; it stays
    /// exportable.</summary>
    UnsupportedPayload,
    /// <summary>Damaged, of another envelope, or noncanonical.</summary>
    Invalid,
  }

  internal Kind Status { get; init; } = Kind.Invalid;
  /// <summary>Why the record is invalid or cannot be decoded, in operator words.</summary>
  internal string Problem { get; init; } = "";
  internal Nv5CalibrationBank? Bank { get; init; }
  /// <summary>Every local radio row names the modem the record was read from.</summary>
  internal bool BelongsToDevice { get; init; }
}

/// <summary>
/// The NV5 modem's 2048-byte ranging calibration bank record, decoded and encoded by the rules of
/// the modem's own codec: little-endian fields at fixed offsets, an inner SHA-256 over the record
/// with its digest field zeroed, and a canonical spelling for every value, so a record has exactly
/// one valid encoding.
/// </summary>
/// <remarks>
/// Decoding validates the whole record before returning anything. An intact record with an
/// unknown envelope or payload stays carryable but is not interpreted. A bank names the modem it
/// belongs to by the 12-byte MCU UID that begins the modem's 18-byte uid2. Checked state and
/// evidence kind are claims the record carries, not a proof of accuracy.
/// </remarks>
internal sealed class Nv5CalibrationBank {
  internal const int RecordBytes = 2048;
  internal const int Slots = 29;
  internal const ushort EnvelopeVersion = 1;
  internal const ushort PayloadVersion = 1;
  internal const uint SemanticsAbi = 2;
  internal const ushort ModelVersion = 1;
  internal const ushort AggregationVersion = 1;
  internal const int MaximumRadios = 2;
  internal const int MaximumProfiles = 2;
  internal const int MaximumEntries = 8;
  internal const int MaximumEntriesPerProfile = 4;

  private const int Header = 128;
  private const int RadiosAt = Header;
  private const int ProfilesAt = RadiosAt + 2 * RadioRow;
  private const int EntriesAt = ProfilesAt + 2 * ProfileRow;
  private const int ReservedAt = EntriesAt + 8 * EntryRow;
  private const int RadioRow = 64;
  private const int ProfileRow = 160;
  private const int EntryRow = 176;
  private const ulong NegativeZero = 0x8000000000000000UL;

  private static readonly byte[] Magic = "NV5C"u8.ToArray();
  private static readonly byte[] ResourceDomain = [.. "NV5.CALBANK"u8, 0, 1];

  internal uint Generation { get; set; }
  internal ulong Revision { get; set; }
  internal byte[] ArtifactDigest { get; set; } = new byte[32];
  internal List<Nv5BankRadio> Radios { get; } = [];
  internal List<Nv5BankProfile> Profiles { get; } = [];
  internal List<Nv5BankEntry> Entries { get; } = [];

  /// <summary>SHA-256 over "NV5.CALBANK\0\x01" and the exact record: the modem's digest of its
  /// calibration resource, distinct from the record's own integrity digest.</summary>
  internal static byte[] ResourceDigest(ReadOnlySpan<byte> record) {
    using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    hash.AppendData(ResourceDomain);
    hash.AppendData(record);
    return hash.GetHashAndReset();
  }

  /// <summary>Recognizes the fixed envelope and its integrity digest without interpreting the
  /// payload. An unknown envelope version is reported before its integrity is checked.</summary>
  internal static Nv5BankStatus ValidateEnvelope(ReadOnlySpan<byte> record) {
    if (record.Length != RecordBytes || !record[..4].SequenceEqual(Magic)
        || Get(record, 8, 2) != RecordBytes || Get(record, 10, 2) != Header) {
      return Nv5BankStatus.InvalidEnvelope;
    }
    if (Get(record, 4, 2) != EnvelopeVersion) {
      return Nv5BankStatus.UnsupportedEnvelope;
    }
    return RecordDigest(record).AsSpan().SequenceEqual(record.Slice(24, 32))
        ? Nv5BankStatus.Ok : Nv5BankStatus.InvalidEnvelope;
  }

  /// <summary>
  /// The modem's own admission of a payload: its version, canonical spelling and consistency,
  /// every local radio on the modem whose 12-byte MCU UID is given, and only checked, measured
  /// corrections. The envelope must be validated separately.
  /// </summary>
  internal static Nv5BankStatus InspectPayload(ReadOnlySpan<byte> record,
      ReadOnlySpan<byte> localUid) {
    if (record.Length != RecordBytes) {
      return Nv5BankStatus.InvalidEnvelope;
    }
    if (Get(record, 6, 2) != PayloadVersion) {
      return Nv5BankStatus.UnsupportedPayload;
    }
    if (!CanonicalPayload(record)) {
      return Nv5BankStatus.InvalidBank;
    }
    Nv5CalibrationBank bank = DecodeUnchecked(record);
    if (!bank.Valid()) {
      return Nv5BankStatus.InvalidBank;
    }
    if (!bank.OnModem(localUid)) {
      return Nv5BankStatus.KeyMismatch;
    }
    return bank.Entries.Any(entry => !entry.Checked
        || entry.Evidence == (byte)Nv5CalibrationEvidence.Synthetic)
        ? Nv5BankStatus.InvalidModel : Nv5BankStatus.Ok;
  }

  /// <summary>Validates the complete record, envelope first, and decodes it; nothing is returned
  /// for a record that is not wholly valid.</summary>
  internal static Nv5BankStatus Decode(ReadOnlySpan<byte> record, out Nv5CalibrationBank? bank) {
    bank = null;
    Nv5BankStatus envelope = ValidateEnvelope(record);
    if (envelope != Nv5BankStatus.Ok) {
      return envelope;
    }
    if (Get(record, 6, 2) != PayloadVersion) {
      return Nv5BankStatus.UnsupportedPayload;
    }
    if (!CanonicalPayload(record)) {
      return Nv5BankStatus.InvalidBank;
    }
    Nv5CalibrationBank decoded = DecodeUnchecked(record);
    if (!decoded.Valid()) {
      return Nv5BankStatus.InvalidBank;
    }
    bank = decoded;
    return Nv5BankStatus.Ok;
  }

  /// <summary>The canonical record of this bank, or nothing when the bank is not valid.</summary>
  internal Nv5BankStatus Encode(out byte[] record) {
    record = [];
    if (!Valid()) {
      return Nv5BankStatus.InvalidBank;
    }
    byte[] output = Envelope(Generation, Revision);
    ArtifactDigest.CopyTo(output, 56);
    output[88] = (byte)Radios.Count;
    output[89] = (byte)Profiles.Count;
    output[90] = (byte)Entries.Count;
    for (int i = 0; i < Radios.Count; i++) {
      // A local assembly ID is written only while a whole-assembly entry of that radio uses it.
      bool assemblyUsed = Entries.Any(entry => entry.Scope == (byte)Nv5CalibrationScope.WholeAssembly
          && Profiles[entry.Profile].Radio == i);
      EncodeRadio(output.AsSpan(RadiosAt + RadioRow * i, RadioRow), Radios[i], assemblyUsed);
    }
    for (int i = 0; i < Profiles.Count; i++) {
      EncodeProfile(output.AsSpan(ProfilesAt + ProfileRow * i, ProfileRow), Profiles[i]);
    }
    for (int i = 0; i < Entries.Count; i++) {
      EncodeEntry(output.AsSpan(EntriesAt + EntryRow * i, EntryRow), Entries[i]);
    }
    RecordDigest(output).CopyTo(output, 24);
    record = output;
    return Nv5BankStatus.Ok;
  }

  /// <summary>The canonical explicit clear: no radios, profiles or entries, under the given bank
  /// generation and revision.</summary>
  internal static byte[] EncodeEmpty(uint generation, ulong revision) {
    byte[] output = Envelope(generation, revision);
    RecordDigest(output).CopyTo(output, 24);
    return output;
  }

  /// <summary>Decodes a record for display, saying in operator words why it cannot be
  /// read.</summary>
  /// <param name="deviceUid">The 18-byte uid2 of the modem the record was read from; its first 12
  /// bytes are the MCU UID a bank's radios carry.</param>
  internal static Nv5CalibrationBankView Inspect(byte[] record, ReadOnlySpan<byte> deviceUid) {
    if (record.Length != RecordBytes) {
      return new() { Problem = "it is not a 2048-byte bank" };
    }
    Nv5BankStatus envelope = ValidateEnvelope(record);
    if (envelope != Nv5BankStatus.Ok) {
      // An unknown envelope stops the check before its integrity: newer firmware may read it, so
      // it is not called damaged.
      return new() {
        Status = envelope == Nv5BankStatus.UnsupportedEnvelope
            ? Nv5CalibrationBankView.Kind.UnsupportedPayload : Nv5CalibrationBankView.Kind.Invalid,
        Problem = StatusText(envelope),
      };
    }
    Nv5BankStatus decoded = Decode(record, out Nv5CalibrationBank? bank);
    if (decoded != Nv5BankStatus.Ok || bank == null) {
      return new() {
        Status = decoded == Nv5BankStatus.UnsupportedPayload
            ? Nv5CalibrationBankView.Kind.UnsupportedPayload : Nv5CalibrationBankView.Kind.Invalid,
        Problem = SemanticsProblem(record) ?? StatusText(decoded),
      };
    }
    ReadOnlySpan<byte> mcu = deviceUid.Length >= 12 ? deviceUid[..12] : [];
    return new() {
      Status = bank.Entries.Count == 0
          ? Nv5CalibrationBankView.Kind.Empty : Nv5CalibrationBankView.Kind.Valid,
      Bank = bank,
      BelongsToDevice = mcu.Length == 12 && bank.OnModem(mcu),
    };
  }

  /// <summary>Every local radio of this bank names the modem with this 12-byte MCU UID.</summary>
  internal bool OnModem(ReadOnlySpan<byte> mcuUid) {
    foreach (Nv5BankRadio radio in Radios) {
      if (!radio.Uid.AsSpan().SequenceEqual(mcuUid)) {
        return false;
      }
    }
    return true;
  }

  /// <summary>Why the modem would refuse to load this bank, by its own admission check; empty
  /// when it admits it.</summary>
  internal static string Refusal(byte[] record, ReadOnlySpan<byte> deviceUid) {
    if (record.Length != RecordBytes) {
      return "it is not a 2048-byte bank";
    }
    Nv5BankStatus envelope = ValidateEnvelope(record);
    if (envelope != Nv5BankStatus.Ok) {
      return StatusText(envelope);
    }
    ReadOnlySpan<byte> mcu = deviceUid.Length >= 12 ? deviceUid[..12] : new byte[12];
    return InspectPayload(record, mcu) switch {
      Nv5BankStatus.Ok => "",
      Nv5BankStatus.KeyMismatch => "its radios belong to another modem",
      Nv5BankStatus.InvalidModel => "it holds a correction that is unchecked or synthetic",
      Nv5BankStatus.UnsupportedPayload => StatusText(Nv5BankStatus.UnsupportedPayload),
      _ => SemanticsProblem(record) ?? StatusText(Nv5BankStatus.InvalidBank),
    };
  }

  /// <summary>The same bank sealed under another generation and revision, as the next bank of the
  /// modem that takes it; or why it cannot be.</summary>
  internal static (byte[] Record, string Problem) Rebase(byte[] record, uint generation,
      ulong revision) {
    if (record.Length != RecordBytes) {
      return ([], "The bank is not 2048 bytes long.");
    }
    Nv5BankStatus decoded = Decode(record, out Nv5CalibrationBank? bank);
    if (decoded != Nv5BankStatus.Ok || bank == null) {
      return ([], $"The bank cannot be re-sealed: {SemanticsProblem(record)
          ?? StatusText(decoded)}.");
    }
    if (bank.Entries.Count == 0) {
      return (EncodeEmpty(generation, revision), "");
    }
    bank.Generation = generation;
    bank.Revision = revision;
    Nv5BankStatus encoded = bank.Encode(out byte[] sealedRecord);
    return encoded == Nv5BankStatus.Ok
        ? (sealedRecord, "")
        : ([], $"The bank cannot be re-sealed: {StatusText(encoded)}.");
  }

  internal static string StatusText(Nv5BankStatus status) => status switch {
    Nv5BankStatus.Ok => "",
    Nv5BankStatus.InvalidEnvelope => "its envelope or integrity digest is damaged",
    Nv5BankStatus.UnsupportedEnvelope => "its envelope version is unknown",
    Nv5BankStatus.UnsupportedPayload => "its payload version is not one this application reads",
    Nv5BankStatus.InvalidBank => "its contents are inconsistent or not canonical",
    Nv5BankStatus.InvalidKey => "an entry names an invalid radio profile",
    Nv5BankStatus.InvalidModel => "an entry holds an invalid correction model",
    Nv5BankStatus.KeyMismatch => "an entry does not match its own key",
    _ => "the codec reported an unknown result",
  };

  /// <summary>The text of a fixed-size, zero-padded identifier.</summary>
  internal static string Text(byte[] bytes) {
    int end = Array.IndexOf(bytes, (byte)0);
    return Encoding.ASCII.GetString(bytes, 0, end < 0 ? bytes.Length : end);
  }

  /// <summary>
  /// A bank otherwise readable whose profiles name another ranging-semantics version: the modem
  /// refuses it, and the operator needs to know that it was made for other firmware rather than
  /// that it is damaged.
  /// </summary>
  private static string? SemanticsProblem(ReadOnlySpan<byte> record) {
    if (record.Length != RecordBytes || Get(record, 6, 2) != PayloadVersion) {
      return null;
    }
    int profiles = record[89];
    for (int i = 0; i < profiles && i < MaximumProfiles; i++) {
      uint semantics = (uint)Get(record, ProfilesAt + ProfileRow * i + 4, 4);
      if (semantics != SemanticsAbi && semantics != 0) {
        return $"it was made for ranging semantics {semantics}, and this firmware needs "
            + $"{SemanticsAbi}: calibrate again with current firmware";
      }
    }
    return null;
  }

  private static ulong Get(ReadOnlySpan<byte> data, int offset, int bytes) {
    ulong value = 0;
    for (int i = 0; i < bytes; i++) {
      value |= (ulong)data[offset + i] << (8 * i);
    }
    return value;
  }

  private static void Put(Span<byte> data, int offset, ulong value, int bytes) {
    for (int i = 0; i < bytes; i++) {
      data[offset + i] = (byte)(value >> (8 * i));
    }
  }

  /// <summary>Every numeric zero is written as positive zero.</summary>
  private static void PutDouble(Span<byte> data, int offset, double value) =>
      Put(data, offset, value == 0 ? 0 : BitConverter.DoubleToUInt64Bits(value), 8);

  private static double GetDouble(ReadOnlySpan<byte> data, int offset) =>
      BitConverter.UInt64BitsToDouble(Get(data, offset, 8));

  private static bool Zero(ReadOnlySpan<byte> data, int begin, int end) =>
      !data[begin..end].ContainsAnyExcept((byte)0);

  private static bool Nonzero(byte[] bytes) => bytes.AsSpan().ContainsAnyExcept((byte)0);

  private static byte[] Envelope(uint generation, ulong revision) {
    var output = new byte[RecordBytes];
    Magic.CopyTo(output, 0);
    Put(output, 4, EnvelopeVersion, 2);
    Put(output, 6, PayloadVersion, 2);
    Put(output, 8, RecordBytes, 2);
    Put(output, 10, Header, 2);
    Put(output, 12, generation, 4);
    Put(output, 16, revision, 8);
    return output;
  }

  /// <summary>The record's own SHA-256, taken with its digest field as zeros.</summary>
  private static byte[] RecordDigest(ReadOnlySpan<byte> record) {
    using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    hash.AppendData(record[..24]);
    hash.AppendData(new byte[32]);
    hash.AppendData(record[56..]);
    return hash.GetHashAndReset();
  }

  /// <summary>Exactly one spelling of a schema-1 payload: bounded counts, zero padding, zero
  /// unused rows, positive zeroes and no unused assembly bytes.</summary>
  private static bool CanonicalPayload(ReadOnlySpan<byte> data) {
    int radios = data[88], profiles = data[89], entries = data[90];
    Span<bool> assemblyUsed = stackalloc bool[MaximumRadios];
    if (radios > MaximumRadios || profiles > MaximumProfiles || entries > MaximumEntries
        || !Zero(data, 91, Header) || !Zero(data, ReservedAt, RecordBytes)) {
      return false;
    }
    for (int i = 0; i < radios; i++) {
      if (!Zero(data, RadiosAt + RadioRow * i + 13, RadiosAt + RadioRow * i + 16)) {
        return false;
      }
    }
    for (int i = 0; i < profiles; i++) {
      int p = ProfilesAt + ProfileRow * i;
      int n = data[p + 25];
      if (data[p + 20] >= radios || n == 0 || n > Slots || data[p + 23] > 1
          || !Zero(data, p + 29, p + 32) || !Zero(data, p + 32 + 4 * n, p + ProfileRow)) {
        return false;
      }
    }
    for (int i = 0; i < entries; i++) {
      int e = EntriesAt + EntryRow * i;
      if (data[e] >= profiles || data[e + 3] > 1 || data[e + 7] != 0) {
        return false;
      }
      if (data[e + 1] == (byte)Nv5CalibrationScope.WholeAssembly) {
        assemblyUsed[data[ProfilesAt + ProfileRow * data[e] + 20]] = true;
      }
      for (int offset = 108; offset <= 140; offset += 8) {
        if (Get(data, e + offset, 8) == NegativeZero) {
          return false;
        }
      }
    }
    for (int i = 0; i < radios; i++) {
      if (!assemblyUsed[i]
          && !Zero(data, RadiosAt + RadioRow * i + 48, RadiosAt + RadioRow * (i + 1))) {
        return false;
      }
    }
    return Zero(data, RadiosAt + RadioRow * radios, ProfilesAt)
        && Zero(data, ProfilesAt + ProfileRow * profiles, EntriesAt)
        && Zero(data, EntriesAt + EntryRow * entries, ReservedAt);
  }

  private static Nv5CalibrationBank DecodeUnchecked(ReadOnlySpan<byte> data) {
    var bank = new Nv5CalibrationBank {
      Generation = (uint)Get(data, 12, 4),
      Revision = Get(data, 16, 8),
      ArtifactDigest = data.Slice(56, 32).ToArray(),
    };
    for (int i = 0; i < data[88]; i++) {
      ReadOnlySpan<byte> row = data.Slice(RadiosAt + RadioRow * i, RadioRow);
      bank.Radios.Add(new Nv5BankRadio {
        Uid = row[..12].ToArray(),
        Channel = row[12],
        Path = row.Slice(16, 32).ToArray(),
        Assembly = row.Slice(48, 16).ToArray(),
      });
    }
    for (int i = 0; i < data[89]; i++) {
      ReadOnlySpan<byte> row = data.Slice(ProfilesAt + ProfileRow * i, ProfileRow);
      var profile = new Nv5BankProfile {
        Model = (ushort)Get(row, 0, 2),
        Aggregation = (ushort)Get(row, 2, 2),
        Semantics = (uint)Get(row, 4, 4),
        BandwidthHz = (uint)Get(row, 8, 4),
        Pram = (uint)Get(row, 12, 4),
        RequestedDelay = (uint)Get(row, 16, 4),
        Radio = row[20],
        Role = row[21],
        SpreadingFactor = row[22],
        Extended = row[23] != 0,
        ResponseSymbols = row[24],
        Exchanges = row[25],
        PowerDbm = (sbyte)row[26],
        PersistentPolicy = row[27],
        MaximumGroup = row[28],
      };
      for (int slot = 0; slot < Slots; slot++) {
        profile.CarriersHz[slot] = (uint)Get(row, 32 + 4 * slot, 4);
      }
      bank.Profiles.Add(profile);
    }
    for (int i = 0; i < data[90]; i++) {
      ReadOnlySpan<byte> row = data.Slice(EntriesAt + EntryRow * i, EntryRow);
      bank.Entries.Add(new Nv5BankEntry {
        Profile = row[0],
        Scope = row[1],
        Evidence = row[2],
        Checked = row[3] != 0,
        PeerChannel = row[4],
        PeerRole = row[5],
        PeerPowerDbm = (sbyte)row[6],
        PeerUid = row.Slice(8, 12).ToArray(),
        PeerAssembly = row.Slice(20, 16).ToArray(),
        PeerPath = row.Slice(36, 32).ToArray(),
        PeerPram = (uint)Get(row, 68, 4),
        PeerRequestedDelay = (uint)Get(row, 72, 4),
        KeyDigest = row.Slice(76, 32).ToArray(),
        OffsetMetres = GetDouble(row, 108),
        IndependentVariance = GetDouble(row, 116),
        PersistentVariance = GetDouble(row, 124),
        MinimumMetres = GetDouble(row, 132),
        MaximumMetres = GetDouble(row, 140),
        MaximumSpanMicros = Get(row, 148, 8),
        MinimumRssiDbm = (short)Get(row, 156, 2),
        MaximumRssiDbm = (short)Get(row, 158, 2),
        CalibrationId = row.Slice(160, 16).ToArray(),
      });
    }
    return bank;
  }

  private static void EncodeRadio(Span<byte> row, Nv5BankRadio radio, bool assemblyUsed) {
    radio.Uid.CopyTo(row);
    row[12] = radio.Channel;
    radio.Path.CopyTo(row[16..]);
    if (assemblyUsed) {
      radio.Assembly.CopyTo(row[48..]);
    }
  }

  private static void EncodeProfile(Span<byte> row, Nv5BankProfile profile) {
    Put(row, 0, profile.Model, 2);
    Put(row, 2, profile.Aggregation, 2);
    Put(row, 4, profile.Semantics, 4);
    Put(row, 8, profile.BandwidthHz, 4);
    Put(row, 12, profile.Pram, 4);
    Put(row, 16, profile.RequestedDelay, 4);
    row[20] = profile.Radio;
    row[21] = profile.Role;
    row[22] = profile.SpreadingFactor;
    row[23] = profile.Extended ? (byte)1 : (byte)0;
    row[24] = profile.ResponseSymbols;
    row[25] = profile.Exchanges;
    row[26] = (byte)profile.PowerDbm;
    row[27] = profile.PersistentPolicy;
    row[28] = profile.MaximumGroup;
    for (int slot = 0; slot < profile.Exchanges; slot++) {
      Put(row, 32 + 4 * slot, profile.CarriersHz[slot], 4);
    }
  }

  private static void EncodeEntry(Span<byte> row, Nv5BankEntry entry) {
    row[0] = entry.Profile;
    row[1] = entry.Scope;
    row[2] = entry.Evidence;
    row[3] = entry.Checked ? (byte)1 : (byte)0;
    row[4] = entry.PeerChannel;
    row[5] = entry.PeerRole;
    row[6] = (byte)entry.PeerPowerDbm;
    entry.PeerUid.CopyTo(row[8..]);
    entry.PeerAssembly.CopyTo(row[20..]);
    entry.PeerPath.CopyTo(row[36..]);
    Put(row, 68, entry.PeerPram, 4);
    Put(row, 72, entry.PeerRequestedDelay, 4);
    entry.KeyDigest.CopyTo(row[76..]);
    PutDouble(row, 108, entry.OffsetMetres);
    PutDouble(row, 116, entry.IndependentVariance);
    PutDouble(row, 124, entry.PersistentVariance);
    PutDouble(row, 132, entry.MinimumMetres);
    PutDouble(row, 140, entry.MaximumMetres);
    Put(row, 148, entry.MaximumSpanMicros, 8);
    Put(row, 156, (ushort)entry.MinimumRssiDbm, 2);
    Put(row, 158, (ushort)entry.MaximumRssiDbm, 2);
    entry.CalibrationId.CopyTo(row[160..]);
  }

  /// <summary>Semantic validation of the whole bank, as the modem validates it.</summary>
  private bool Valid() {
    if (Radios.Count > MaximumRadios || Profiles.Count > MaximumProfiles
        || Entries.Count > MaximumEntries || !SizesValid()) {
      return false;
    }
    if (Entries.Count == 0) {
      return Radios.Count == 0 && Profiles.Count == 0 && !Nonzero(ArtifactDigest);
    }
    if (Radios.Count == 0 || Profiles.Count == 0 || Generation == 0 || Revision == 0
        || !Nonzero(ArtifactDigest)) {
      return false;
    }
    Span<int> usedRadios = stackalloc int[MaximumRadios];
    Span<int> usedProfiles = stackalloc int[MaximumProfiles];
    for (int i = 0; i < Radios.Count; i++) {
      Nv5BankRadio radio = Radios[i];
      if (!Nonzero(radio.Uid) || !PathValid(radio.Path) || radio.Channel is < 1 or > 2) {
        return false;
      }
      if (i > 0 && (!radio.Uid.AsSpan().SequenceEqual(Radios[0].Uid)
          || radio.Channel == Radios[0].Channel)) {
        return false;
      }
    }
    for (int i = 0; i < Profiles.Count; i++) {
      Nv5BankProfile profile = Profiles[i];
      if (!ProfileValid(profile, Radios.Count)) {
        return false;
      }
      if (i > 0 && SameProfile(profile, Profiles[0])) {
        return false;
      }
      usedRadios[profile.Radio]++;
    }
    for (int i = 0; i < Entries.Count; i++) {
      Nv5BankEntry entry = Entries[i];
      if (entry.Profile >= Profiles.Count) {
        return false;
      }
      Nv5BankProfile profile = Profiles[entry.Profile];
      if (!EntryValid(profile, Radios[profile.Radio], entry)
          || ++usedProfiles[entry.Profile] > MaximumEntriesPerProfile) {
        return false;
      }
      for (int j = 0; j < i; j++) {
        Nv5BankEntry other = Entries[j];
        if (entry.KeyDigest.AsSpan().SequenceEqual(other.KeyDigest)
            || (entry.Profile == other.Profile && entry.Scope == other.Scope
                && entry.PeerUid.AsSpan().SequenceEqual(other.PeerUid)
                && entry.PeerChannel == other.PeerChannel
                && entry.PeerPath.AsSpan().SequenceEqual(other.PeerPath))) {
          return false;
        }
      }
    }
    for (int i = 0; i < Radios.Count; i++) {
      if (usedRadios[i] == 0) {
        return false;
      }
    }
    for (int i = 0; i < Profiles.Count; i++) {
      if (usedProfiles[i] == 0) {
        return false;
      }
    }
    return true;
  }

  /// <summary>Fixed-size fields of a bank built in memory; a decoded bank always has them.</summary>
  private bool SizesValid() =>
      ArtifactDigest.Length == 32
      && Radios.All(radio => radio.Uid.Length == 12 && radio.Path.Length == 32
          && radio.Assembly.Length == 16)
      && Profiles.All(profile => profile.CarriersHz.Length == Slots)
      && Entries.All(entry => entry.KeyDigest.Length == 32 && entry.PeerUid.Length == 12
          && entry.PeerPath.Length == 32 && entry.PeerAssembly.Length == 16
          && entry.CalibrationId.Length == 16);

  /// <summary>A nonempty ASCII identifier of letters, digits and "/_-.", then zeros.</summary>
  private static bool PathValid(byte[] path) {
    int end = Array.IndexOf(path, (byte)0);
    return end > 0
        && path.Take(end).All(c => c is (>= (byte)'a' and <= (byte)'z')
            or (>= (byte)'A' and <= (byte)'Z') or (>= (byte)'0' and <= (byte)'9')
            or (byte)'/' or (byte)'_' or (byte)'-' or (byte)'.')
        && path.Skip(end).All(c => c == 0);
  }

  private static bool WaveformValid(uint bandwidth, byte spreading, byte response, byte exchanges) =>
      bandwidth is 125000 or 250000 or 500000 or 1000000
      && spreading is >= 5 and <= 10 && response is >= 1 and <= 63
      && exchanges is >= 1 and <= Slots;

  private static bool ProfileValid(Nv5BankProfile profile, int radios) =>
      profile.Radio < radios && profile.Role <= 1 && profile.Semantics == SemanticsAbi
      && profile.Model == ModelVersion && profile.Aggregation == AggregationVersion
      && profile.Pram != 0
      && WaveformValid(profile.BandwidthHz, profile.SpreadingFactor, profile.ResponseSymbols,
          profile.Exchanges)
      && profile.CarriersHz.Take(profile.Exchanges).All(carrier => carrier != 0)
      && profile.PersistentPolicy <= (byte)Nv5PersistentPolicy.JointEnvelopeAdditional
      && profile.MaximumGroup is >= 1 and <= 4;

  /// <summary>Duplicate profiles are refused even when their persistent policies differ.</summary>
  private static bool SameProfile(Nv5BankProfile a, Nv5BankProfile b) =>
      a.Radio == b.Radio && a.Role == b.Role && a.Pram == b.Pram
      && a.RequestedDelay == b.RequestedDelay && a.PowerDbm == b.PowerDbm
      && a.Semantics == b.Semantics && a.Model == b.Model && a.Aggregation == b.Aggregation
      && a.BandwidthHz == b.BandwidthHz && a.SpreadingFactor == b.SpreadingFactor
      && a.Extended == b.Extended && a.ResponseSymbols == b.ResponseSymbols
      && a.Exchanges == b.Exchanges
      && a.CarriersHz.AsSpan(0, a.Exchanges).SequenceEqual(b.CarriersHz.AsSpan(0, b.Exchanges));

  private static bool EvidenceValid(byte evidence, byte scope) =>
      evidence == (byte)Nv5CalibrationEvidence.Synthetic
      || (evidence == (byte)Nv5CalibrationEvidence.Conducted
          && scope == (byte)Nv5CalibrationScope.RfConnectorPair)
      || (evidence == (byte)Nv5CalibrationEvidence.Radiated
          && scope == (byte)Nv5CalibrationScope.WholeAssembly);

  /// <summary>The numeric model: a finite offset, nonnegative variances, and a nonempty
  /// applicability domain.</summary>
  private static bool ModelValid(Nv5BankEntry entry) =>
      double.IsFinite(entry.OffsetMetres)
      && double.IsFinite(entry.IndependentVariance) && entry.IndependentVariance >= 0
      && double.IsFinite(entry.PersistentVariance) && entry.PersistentVariance >= 0
      && double.IsFinite(entry.MinimumMetres) && entry.MinimumMetres > 0
      && double.IsFinite(entry.MaximumMetres) && entry.MaximumMetres >= entry.MinimumMetres
      && entry.MaximumSpanMicros != 0 && entry.MinimumRssiDbm <= entry.MaximumRssiDbm;

  private static bool EntryValid(Nv5BankProfile profile, Nv5BankRadio radio, Nv5BankEntry entry) {
    if (entry.PeerRole > 1 || entry.Scope > (byte)Nv5CalibrationScope.WholeAssembly
        || !EvidenceValid(entry.Evidence, entry.Scope) || !Nonzero(entry.KeyDigest)
        || !Nonzero(entry.CalibrationId) || !Nonzero(entry.PeerUid) || !PathValid(entry.PeerPath)
        || entry.PeerChannel is < 1 or > 2 || entry.PeerPram == 0 || !ModelValid(entry)) {
      return false;
    }
    return !radio.Uid.AsSpan().SequenceEqual(entry.PeerUid) && profile.Role != entry.PeerRole
        && (entry.Scope == (byte)Nv5CalibrationScope.WholeAssembly
            ? Nonzero(radio.Assembly) && Nonzero(entry.PeerAssembly)
            : !Nonzero(entry.PeerAssembly));
  }
}
