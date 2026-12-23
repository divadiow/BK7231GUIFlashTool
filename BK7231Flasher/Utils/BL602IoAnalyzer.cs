using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace BK7231Flasher
{
    /// <summary>
    /// Evidence-oriented BL602 I/O analyser.
    ///
    /// This is a managed C# port of the useful parts of the standalone Python
    /// BL602 dump analyser.  It deliberately produces a plain-text I/O report;
    /// it does not generate an OpenBeken template and does not infer active-high
    /// or active-low electrical levels.
    /// </summary>
    public static class BL602IoAnalyzer
    {
        private const uint FdtMagic = 0xD00DFEED;
        private static readonly byte[] FdtMagicBytes = { 0xD0, 0x0D, 0xFE, 0xED };
        private static readonly byte[] PartitionMagicBytes = { (byte)'B', (byte)'F', (byte)'P', (byte)'T' };
        private const int PartitionHeaderSize = 16;
        private const int PartitionEntrySize = 36;
        private const int FlashSectorSize = 0x1000;
        private const uint FdtBeginNode = 1;
        private const uint FdtEndNode = 2;
        private const uint FdtProp = 3;
        private const uint FdtNop = 4;
        private const uint FdtEnd = 9;
        private const int DefaultUnusedPin = 200;

        public enum Confidence
        {
            Low = 1,
            Medium = 2,
            High = 3,
            VeryHigh = 4,
        }

        public sealed class AnalysisOptions
        {
            public bool DeepApplicationScan { get; set; }
            public bool IncludeGenericPeripheralClues { get; set; } = true;
            public int UnusedPinSentinel { get; set; } = DefaultUnusedPin;
        }

        internal enum Proof
        {
            Other, InputConfig, OutputConfig, Write, ChannelOutput, Secondary, DirectPwm, NamedOutput, Meter, Log, Driver, Conditional, Read, TableInput
        }

        public enum EvidenceClass
        {
            Diagnostic, Configured, Likely
        }

        public sealed class Finding
        {
            public EvidenceClass Category { get; internal set; }
            public int Pin { get; set; }
            public string Function { get; set; }
            public Confidence ConfidenceLevel { get; set; }
            public Confidence BaseConfidence { get; internal set; }
            public string ConfidenceReason { get; internal set; }
            internal Proof Kind;
            internal string ClaimKey;
            internal int SupportSite = -1;
            internal int[] PropertyOffsets = Array.Empty<int>();
            internal bool ConflictingDeclaration;
            public string Source { get; set; }
            public string Evidence { get; set; }
            public bool IsGenericClue { get; set; }
        }

        public sealed class DtbSummary
        {
            public int Offset { get; set; }
            public int Size { get; set; }
            public string Schema { get; set; }
            public string Model { get; set; }
            public string PcbaName { get; set; }
            public string Compatible { get; set; }
        }

        public sealed class PartitionEntrySummary
        {
            public string Name { get; set; }
            public uint Address { get; set; }
            public uint Length { get; set; }
            public int ActiveSlot { get; set; }
        }

        public sealed class PartitionTableSummary
        {
            public int Offset { get; set; }
            public uint Age { get; set; }
            public int ValidCopyCount { get; set; }
            public List<PartitionEntrySummary> Entries { get; } = new List<PartitionEntrySummary>();
        }

        public sealed class PersistentConfigSummary
        {
            public uint Offset { get; set; }
            public uint Length { get; set; }
            public string Format { get; set; }
            public int NamedEntryCount { get; set; }
            public List<string> HardwareKeyNames { get; } = new List<string>();
            public List<PersistentConfigRecordSummary> InterestingRecords { get; } =
                new List<PersistentConfigRecordSummary>();
        }

        public sealed class PersistentConfigRecordSummary
        {
            public string Name { get; set; }
            public string Value { get; set; }
        }

        public sealed class AnalysisResult
        {
            public string DisplayName { get; set; }
            public int FileSize { get; set; }
            public List<DtbSummary> Dtbs { get; } = new List<DtbSummary>();
            public List<PartitionTableSummary> PartitionTables { get; } = new List<PartitionTableSummary>();
            public List<PersistentConfigSummary> PersistentConfigs { get; } = new List<PersistentConfigSummary>();
            public List<string> ProductIds { get; } = new List<string>();
            public List<string> ApplicationMarkers { get; } = new List<string>();
            public List<Finding> Findings { get; } = new List<Finding>();
            public List<string> Diagnostics { get; } = new List<string>();
            public List<string> Notes { get; } = new List<string>();
            public int ApplicationScanStart { get; set; }
            public int ApplicationScanEnd { get; set; }
            public int DecodedInstructionCount { get; set; }

            internal readonly HashSet<int> MixedUsePins = new HashSet<int>();
            internal bool ConditionalMeter;
            internal readonly HashSet<int> FactoryPins = new HashSet<int>();
            internal readonly Dictionary<string, int> MeterDefaults = new Dictionary<string, int>();

            // Findings remains the complete audit trail for existing callers.
            public IEnumerable<Finding> LikelyAssignments => Findings.Where(f => f.Category == EvidenceClass.Likely);
            public int? SwitchInitialisationCount { get; internal set; }
            public int? ChannelReaderCapacity { get; internal set; }

            public bool FoundAnyDtb => Dtbs.Count != 0;

            public string ToPlainText(bool includeDiagnostics)
            {
                StringBuilder builder = new StringBuilder();
                builder.AppendLine("BL602 I/O findings");
                builder.AppendLine(new string('=', 78));
                builder.AppendLine("Evidence report only — not a ready-to-use template.");
                builder.AppendLine("Firmware-configured pins do not prove populated hardware or polarity.");
                builder.AppendLine("The mapping may be incomplete. Verify before use.");

                List<Finding> selected = Findings
                    .OrderBy(item => item.Pin)
                    .ThenByDescending(item => item.ConfidenceLevel)
                    .ThenBy(item => item.Function, StringComparer.OrdinalIgnoreCase)
                    .ThenBy(item => item.Source, StringComparer.OrdinalIgnoreCase)
                    .ToList();

                builder.AppendLine("Confidence applies to the observation in its section. Configured slots may be unused.");
                foreach (EvidenceClass category in new[] { EvidenceClass.Likely, EvidenceClass.Configured, EvidenceClass.Diagnostic })
                {
                    var section = selected.Where(f => f.Category == category).ToList();
                    if (category == EvidenceClass.Diagnostic && !includeDiagnostics)
                    {
                        if (section.Count > 0)
                            builder.AppendLine("\nDiagnostic GPIO observations hidden (" + section.Count + "). Enable Show diagnostics to inspect.");
                        continue;
                    }
                    if (section.Count == 0 && category != EvidenceClass.Likely)
                        continue;
                    builder.AppendLine();
                    builder.AppendLine(category == EvidenceClass.Likely ? "Likely device assignments" :
                        category == EvidenceClass.Configured ? "Firmware configuration and candidates (use unconfirmed)" :
                        "Diagnostic GPIO observations (no device role inferred)");
                    if (section.Count == 0)
                    {
                        builder.AppendLine("None established. See configuration or diagnostics for clues.");
                        continue;
                    }
                    builder.AppendLine(new string('-', 130));
                    builder.AppendLine(Fixed("GPIO", 7) + Fixed("Observed use / likely function", 52) + Fixed("Confidence", 13) + Fixed("Source", 34) + "Evidence");
                    builder.AppendLine(new string('-', 130));
                    foreach (Finding item in section)
                    {
                        builder.Append(Fixed("GPIO" + item.Pin.ToString(CultureInfo.InvariantCulture), 7));
                        builder.Append(Fixed(item.Function, 52));
                        builder.Append(Fixed(ConfidenceLabel(item.ConfidenceLevel), 13));
                        builder.Append(Fixed(item.Source, 34));
                        builder.Append(item.Evidence ?? string.Empty);
                        if (!string.IsNullOrEmpty(item.ConfidenceReason))
                            builder.Append("  ").Append(item.ConfidenceReason);
                        builder.AppendLine();
                    }
                }

                builder.AppendLine();
                builder.AppendLine("Analysis summary");
                builder.AppendLine(new string('-', 78));
                builder.AppendLine("File: " + DisplayName);
                builder.AppendLine("Size: " + FileSize.ToString("N0", CultureInfo.InvariantCulture) + " bytes");
                builder.AppendLine("DTB candidates: " + Dtbs.Count.ToString(CultureInfo.InvariantCulture));

                if (ProductIds.Count != 0)
                    builder.AppendLine("Application product ID(s): " + string.Join(", ", ProductIds));
                if (ApplicationMarkers.Count != 0)
                    builder.AppendLine("Application markers: " + string.Join(", ", ApplicationMarkers));
                if (DecodedInstructionCount != 0)
                {
                    builder.AppendLine(string.Format(
                        CultureInfo.InvariantCulture,
                        "Application scan: 0x{0:X}-0x{1:X} ({2:N0} decoded RV32/RVC instructions)",
                        ApplicationScanStart,
                        ApplicationScanEnd,
                        DecodedInstructionCount));
                }

                if (PartitionTables.Count != 0)
                {
                    builder.AppendLine();
                    builder.AppendLine("Flash layout");
                    builder.AppendLine(new string('-', 78));
                    foreach (PartitionTableSummary table in PartitionTables)
                    {
                        builder.Append("Validated BFPT @ 0x")
                            .Append(table.Offset.ToString("X8", CultureInfo.InvariantCulture))
                            .Append(", age ").Append(table.Age.ToString(CultureInfo.InvariantCulture))
                            .Append(", ").Append(table.Entries.Count.ToString(CultureInfo.InvariantCulture))
                            .Append(" partition(s)");
                        if (table.ValidCopyCount > 1)
                            builder.Append(", ").Append(table.ValidCopyCount.ToString(CultureInfo.InvariantCulture)).Append(" CRC-valid copies; newest selected");
                        builder.AppendLine();
                        foreach (PartitionEntrySummary partition in table.Entries)
                        {
                            builder.Append("  ").Append(Fixed(partition.Name, 10))
                                .Append(" 0x").Append(partition.Address.ToString("X8", CultureInfo.InvariantCulture))
                                .Append(" + 0x").Append(partition.Length.ToString("X", CultureInfo.InvariantCulture))
                                .AppendLine();
                        }
                    }
                }

                if (PersistentConfigs.Count != 0)
                {
                    builder.AppendLine();
                    builder.AppendLine("Persistent configuration");
                    builder.AppendLine(new string('-', 78));
                    foreach (PersistentConfigSummary config in PersistentConfigs)
                    {
                        builder.Append(config.Format)
                            .Append(" @ 0x").Append(config.Offset.ToString("X8", CultureInfo.InvariantCulture))
                            .Append(": ").Append(config.NamedEntryCount.ToString(CultureInfo.InvariantCulture))
                            .AppendLine(" validated record name" + (config.NamedEntryCount == 1 ? string.Empty : "s"));
                        if (config.InterestingRecords.Count == 0)
                        {
                            builder.AppendLine("  No hardware-related records found.");
                        }
                        else
                        {
                            builder.AppendLine("  Hardware-related persistent records:");
                            foreach (PersistentConfigRecordSummary record in config.InterestingRecords)
                                builder.AppendLine("    " + record.Name + " = " + record.Value);
                        }
                    }
                }

                if (Dtbs.Count != 0)
                {
                    builder.AppendLine();
                    builder.AppendLine("DTB summary");
                    builder.AppendLine(new string('-', 78));
                    for (int index = 0; index < Dtbs.Count; index++)
                    {
                        DtbSummary dtb = Dtbs[index];
                        builder.Append("#").Append(index + 1)
                            .Append(" @ 0x").Append(dtb.Offset.ToString("X8", CultureInfo.InvariantCulture))
                            .Append(", 0x").Append(dtb.Size.ToString("X", CultureInfo.InvariantCulture))
                            .Append(" bytes: ").AppendLine(dtb.Schema ?? "unclassified");
                        if (!string.IsNullOrWhiteSpace(dtb.PcbaName))
                            builder.AppendLine("  PCBA: " + dtb.PcbaName);
                        if (!string.IsNullOrWhiteSpace(dtb.Model))
                            builder.AppendLine("  Model: " + dtb.Model);
                        if (!string.IsNullOrWhiteSpace(dtb.Compatible))
                            builder.AppendLine("  Compatible: " + dtb.Compatible);
                    }
                }

                List<string> diagnostics = Diagnostics.Distinct(StringComparer.Ordinal).ToList();
                if (diagnostics.Count != 0)
                {
                    builder.AppendLine();
                    if (includeDiagnostics)
                    {
                        builder.AppendLine("Diagnostics (not I/O assignments)");
                        builder.AppendLine(new string('-', 78));
                        foreach (string diagnostic in diagnostics)
                            builder.AppendLine("- " + diagnostic);
                    }
                    else
                    {
                        builder.AppendLine("Diagnostics hidden: " + diagnostics.Count.ToString(CultureInfo.InvariantCulture) +
                            " item(s). Enable \"Show diagnostics\" to inspect non-assignment firmware clues.");
                    }
                }

                builder.AppendLine();
                builder.AppendLine("Interpretation notes");
                builder.AppendLine(new string('-', 78));
                builder.AppendLine("- No active-high/active-low electrical level is inferred.");
                builder.AppendLine("- No OpenBeken template is generated; this report is intentionally an I/O evidence table.");
                builder.AppendLine("- Repeated rows can share evidence. Repetition alone does not increase confidence.");
                builder.AppendLine("- Confidence rates each firmware claim. Only separate supporting evidence can raise it. Physical wiring remains unverified.");
                foreach (string note in Notes.Distinct())
                    builder.AppendLine("- " + note);

                return builder.ToString();
            }

            private static string Fixed(string value, int width)
            {
                string text = value ?? string.Empty;
                if (text.Length > width - 1)
                    text = text.Substring(0, width - 2) + "…";
                return text.PadRight(width);
            }

            private static string ConfidenceLabel(Confidence value)
            {
                switch (value)
                {
                    case Confidence.VeryHigh: return "VERY HIGH";
                    case Confidence.High: return "HIGH";
                    case Confidence.Medium: return "MEDIUM";
                    default: return "LOW";
                }
            }
        }

        private sealed class DtbProperty
        {
            public object Value;
            public string Kind;
            public byte[] Raw;
            public int ValueOffset;
        }

        private sealed class DtbHeader
        {
            public int Base;
            public int TotalSize;
            public int StructOffset;
            public int StringsOffset;
            public int ReserveOffset;
            public int Version;
            public int LastCompatibleVersion;
            public int StringsSize;
            public int StructSize;
        }

        private sealed class RvInstruction
        {
            public int Offset;
            public int Size;
            public uint Raw;
            public string Kind = "other";
            public int? Rd;
            public int? Rs1;
            public int? Rs2;
            public int? Imm;
            public int? Target;
            public bool Control;
            public bool Call;
            public int? StoreWidth;
            public string BranchKind;
        }

        private sealed class CallRecord
        {
            public int Offset;
            public int Target;
            public int?[] Args;
            public int InstructionIndex;
        }

        private sealed class ConfigTraceState
        {
            public int InstructionIndex;
            public long?[] Registers = new long?[32];
            public Dictionary<long, int> ObjectModes = new Dictionary<long, int>();
            public int Steps;

            public ConfigTraceState Clone()
            {
                return new ConfigTraceState
                {
                    InstructionIndex = InstructionIndex,
                    Registers = (long?[])Registers.Clone(),
                    ObjectModes = new Dictionary<long, int>(ObjectModes),
                    Steps = Steps,
                };
            }
        }

        private sealed class ConfigApiProof
        {
            public Dictionary<int, string> Directions = new Dictionary<int, string>();
            public string Method;
        }

        private sealed class GpioConfigPrimitiveProof
        {
            public string Kind;
        }

        private sealed class StackPinTuple
        {
            public List<int> Offsets = new List<int>();
            public List<int> Values = new List<int>();
            public List<int> InstructionOffsets = new List<int>();
        }

        private sealed class DigitalOutputCandidate
        {
            public int Target;
            public List<int> Pins = new List<int>();
            public int CallCount;
            public int ResolvedBinaryCalls;
            public List<PinPairCount> ComplementaryPairs = new List<PinPairCount>();
        }

        private sealed class PinPairCount
        {
            public int First;
            public int Second;
            public int Count;
        }

        private sealed class RecentStore
        {
            public int StackOffset;
            public int Value;
            public int InstructionOffset;
        }

        private static readonly KeyValuePair<string, byte[][]>[] ApplicationMarkers =
        {
            new KeyValuePair<string, byte[][]>("direct PWM lighting", new[] { Bytes("loopset_pwm.c"), Bytes("PWM Trigger") }),
            new KeyValuePair<string, byte[][]>("metering framework", new[] { Bytes("dh_measure_mp"), Bytes("pwr_measure_correct") }),
            new KeyValuePair<string, byte[][]>("CHT8315 sensor", new[] { Bytes("doit_cht8315"), Bytes("CHT8315") }),
            new KeyValuePair<string, byte[][]>("BP5758D LED driver", new[] { Bytes("BP5758D") }),
            new KeyValuePair<string, byte[][]>("persistent output sort", new[] { Bytes("KEY_SORT"), Bytes("store pwm output sort") }),
            new KeyValuePair<string, byte[][]>("RGBWC bulb framework", new[] { Bytes("hs_framework_rgbwc_bulb") }),
            new KeyValuePair<string, byte[][]>("RGB controller framework", new[] { Bytes("hs_framework_rgb_controller") }),
            new KeyValuePair<string, byte[][]>("loopset LED", new[] { Bytes("loopset_led.c") }),
            new KeyValuePair<string, byte[][]>("IR framework", new[] { Bytes("loopset_ir"), Bytes("IR Trigger") }),
            new KeyValuePair<string, byte[][]>("SPI lighting", new[] { Bytes("SPI LED"), Bytes("spi_led"), Bytes("loopset_spi") }),
        };

        public static AnalysisResult Analyze(byte[] data, string displayName, AnalysisOptions options = null)
        {
            if (data == null)
                throw new ArgumentNullException(nameof(data));
            if (options == null)
                options = new AnalysisOptions();

            AnalysisResult result = new AnalysisResult
            {
                DisplayName = string.IsNullOrWhiteSpace(displayName) ? "(buffer)" : displayName,
                FileSize = data.Length,
            };

            ExtractStorageSummaries(data, result);

            List<string> layouts = new List<string>();
            List<DtbHeader> headers = FindDtbs(data);
            foreach (DtbHeader header in headers)
            {
                Dictionary<string, Dictionary<string, DtbProperty>> nodes;
                try
                {
                    nodes = ParseTree(data, header);
                }
                catch (Exception ex)
                {
                    result.Notes.Add(string.Format(
                        CultureInfo.InvariantCulture,
                        "DTB at 0x{0:X8} failed validation: {1}",
                        header.Base,
                        ex.Message));
                    continue;
                }

                string schema = IdentifySchema(nodes);
                DtbSummary summary = new DtbSummary
                {
                    Offset = header.Base,
                    Size = header.TotalSize,
                    Schema = schema,
                    Model = AsString(PropertyValue(nodes, "/", "model")),
                    PcbaName = AsString(PropertyValue(nodes, "/", "pcba_name")),
                    Compatible = AsString(PropertyValue(nodes, "/", "compatible")),
                };
                result.Dtbs.Add(summary);

                if (nodes.ContainsKey("/config_gpio"))
                {
                    ExtractConfigGpioFindings(result, nodes, options.UnusedPinSentinel);
                    const string configGpioNote = "A /config_gpio pin is a firmware declaration, not proof that the corresponding component is populated on this PCB; some product-family dumps retain unused variant slots.";
                    if (!result.Notes.Contains(configGpioNote))
                        result.Notes.Add(configGpioNote);
                }

                if (nodes.ContainsKey("/light_config"))
                    layouts.Add(AsString(PropertyValue(nodes, "/light_config", "output_chl")) ?? "");

                ExtractLightingPinUseClues(result, nodes, options.UnusedPinSentinel);
                ExtractGenericGpioClues(result, nodes, options.UnusedPinSentinel);
                if (options.IncludeGenericPeripheralClues)
                    ExtractGenericPeripheralClues(result, nodes, options.UnusedPinSentinel);
            }

            // Identification metadata never authorises a pin assignment.
            result.ProductIds.AddRange(DiscoverProductIds(data));
            List<string> markers = DiscoverMarkers(data);
            result.ApplicationMarkers.AddRange(markers);

            AnalyzeApplication(data, headers, layouts, markers, options.DeepApplicationScan, result);

            NormalizeFindings(result);
            ScoreFindings(result);
            ClassifyFindings(result);
            NormalizeDiagnostics(result);
            if (!result.FoundAnyDtb)
                result.Notes.Add("No valid embedded DTB/FDT blob was found.");
            if (result.Findings.Count == 0)
                result.Notes.Add("No I/O mapping passed the current evidence rules.");
            return result;
        }

        private static byte[] Bytes(string text)
        {
            return Encoding.ASCII.GetBytes(text);
        }

        private static uint ReadBe32(byte[] data, int offset)
        {
            if (offset < 0 || offset + 4 > data.Length)
                throw new EndOfStreamException("BE32 read outside buffer");
            return ((uint)data[offset] << 24) |
                   ((uint)data[offset + 1] << 16) |
                   ((uint)data[offset + 2] << 8) |
                   data[offset + 3];
        }

        private static ushort ReadLe16(byte[] data, int offset)
        {
            return (ushort)(data[offset] | (data[offset + 1] << 8));
        }

        private static uint ReadLe32(byte[] data, int offset)
        {
            return (uint)(data[offset] |
                (data[offset + 1] << 8) |
                (data[offset + 2] << 16) |
                (data[offset + 3] << 24));
        }

        private static void ExtractStorageSummaries(byte[] data, AnalysisResult result)
        {
            List<PartitionTableSummary> tables = FindPartitionTables(data);
            if (tables.Count == 0)
                return;

            PartitionTableSummary selected = tables
                .OrderByDescending(item => item.Age)
                .ThenBy(item => item.Offset)
                .First();
            selected.ValidCopyCount = tables.Count;
            result.PartitionTables.Add(selected);

            PartitionEntrySummary psm = selected.Entries.FirstOrDefault(item =>
                string.Equals(item.Name, "PSM", StringComparison.OrdinalIgnoreCase));
            if (psm == null || psm.Length == 0)
                return;

            long psmEnd = (long)psm.Address + psm.Length;
            if (psm.Address >= data.Length || psmEnd > data.Length)
            {
                result.Notes.Add("The validated PSM partition is not fully present in the supplied data.");
                return;
            }

            Dictionary<string, byte[]> records;
            string format;
            int start = (int)psm.Address;
            int end = (int)psmEnd;
            if (TryReadEasyFlashRecords(data, start, end, out records))
                format = "EasyFlash GRAN=8 PSM";
            else if (TryReadLegacyEnvironmentRecords(data, start, end, out records))
                format = "Legacy key=value PSM";
            else
                return;

            PersistentConfigSummary config = new PersistentConfigSummary
            {
                Offset = psm.Address,
                Length = psm.Length,
                Format = format,
                NamedEntryCount = records.Count,
            };
            config.HardwareKeyNames.AddRange(records.Keys
                .Where(IsHardwareLookingKeyName)
                .OrderBy(item => item, StringComparer.Ordinal));
            foreach (string keyName in config.HardwareKeyNames)
            {
                config.InterestingRecords.Add(new PersistentConfigRecordSummary
                {
                    Name = keyName,
                    Value = FormatPersistentConfigValue(records[keyName]),
                });
            }
            result.PersistentConfigs.Add(config);

            if (config.HardwareKeyNames.Count != 0)
            {
                AddDiagnostic(result, format + " contains hardware-looking key name(s) [" +
                    string.Join(", ", config.HardwareKeyNames) +
                    "]; names alone do not establish their value schema or a GPIO assignment.");
            }
        }

        private static List<PartitionTableSummary> FindPartitionTables(byte[] data)
        {
            List<PartitionTableSummary> results = new List<PartitionTableSummary>();
            int position = 0;
            while (position + PartitionHeaderSize <= data.Length)
            {
                int offset = IndexOf(data, PartitionMagicBytes, position, data.Length);
                if (offset < 0)
                    break;

                PartitionTableSummary table;
                if (TryParsePartitionTable(data, offset, out table))
                    results.Add(table);
                position = offset + 4;
            }
            return results;
        }

        private static bool TryParsePartitionTable(byte[] data, int offset, out PartitionTableSummary table)
        {
            table = null;
            if (offset < 0 || offset + PartitionHeaderSize > data.Length)
                return false;

            int count = ReadLe16(data, offset + 6);
            if (count < 1 || count > 16)
                return false;
            int entriesLength = count * PartitionEntrySize;
            int tableEnd = offset + PartitionHeaderSize + entriesLength + 4;
            if (tableEnd > data.Length)
                return false;

            uint headerCrc = ReadLe32(data, offset + 12);
            uint entriesCrc = ReadLe32(data, offset + PartitionHeaderSize + entriesLength);
            if (Crc32Ieee(data, offset, 12) != headerCrc ||
                Crc32Ieee(data, offset + PartitionHeaderSize, entriesLength) != entriesCrc)
                return false;

            PartitionTableSummary parsed = new PartitionTableSummary
            {
                Offset = offset,
                Age = ReadLe32(data, offset + 8),
            };
            for (int index = 0; index < count; index++)
            {
                int entryOffset = offset + PartitionHeaderSize + index * PartitionEntrySize;
                int nameLength = 0;
                while (nameLength < 8 && data[entryOffset + 3 + nameLength] != 0)
                {
                    byte value = data[entryOffset + 3 + nameLength];
                    if (value < 0x20 || value > 0x7E)
                        return false;
                    nameLength++;
                }
                if (nameLength == 0)
                    return false;

                int activeSlot = data[entryOffset + 2] == 1 ? 1 : 0;
                uint address = ReadLe32(data, entryOffset + (activeSlot == 1 ? 16 : 12));
                uint length = ReadLe32(data, entryOffset + (activeSlot == 1 ? 24 : 20));
                parsed.Entries.Add(new PartitionEntrySummary
                {
                    Name = Encoding.ASCII.GetString(data, entryOffset + 3, nameLength),
                    Address = address,
                    Length = length,
                    ActiveSlot = activeSlot,
                });
            }

            table = parsed;
            return true;
        }

        private static bool TryReadEasyFlashRecords(
            byte[] data,
            int start,
            int end,
            out Dictionary<string, byte[]> records)
        {
            records = new Dictionary<string, byte[]>(StringComparer.Ordinal);
            bool foundHeader = false;
            for (int sector = start; sector <= end - FlashSectorSize; sector += FlashSectorSize)
            {
                if (data[sector + 8] != (byte)'E' || data[sector + 9] != (byte)'F' ||
                    data[sector + 10] != (byte)'4' ||
                    (data[sector + 11] != (byte)'0' && data[sector + 11] != (byte)'1'))
                    continue;

                foundHeader = true;
                int position = sector + 0x14;
                int sectorEnd = sector + FlashSectorSize;
                while (position + 28 <= sectorEnd)
                {
                    if (data[position] == 0xFF)
                        break;
                    uint totalLengthValue = ReadLe32(data, position + 12);
                    if (totalLengthValue < 28 || totalLengthValue > int.MaxValue)
                        break;
                    int totalLength = (int)totalLengthValue;
                    if (totalLength > sectorEnd - position)
                        break;

                    if (data[position] == 0 && data[position + 1] == 0 &&
                        data[position + 8] == (byte)'K' && data[position + 9] == (byte)'V' &&
                        data[position + 10] == (byte)'4' && data[position + 11] == (byte)'0')
                    {
                        int nameLength = data[position + 20];
                        uint valueLengthValue = ReadLe32(data, position + 24);
                        if (valueLengthValue <= int.MaxValue)
                        {
                            int valueLength = (int)valueLengthValue;
                            long payloadLengthValue = 8L + nameLength + valueLength;
                            if (nameLength > 0 && nameLength <= 64 &&
                                payloadLengthValue <= int.MaxValue &&
                                28L + nameLength + valueLength <= totalLength &&
                                position + 20L + payloadLengthValue <= sectorEnd &&
                                position + 28 + nameLength <= sectorEnd &&
                                IsConfigKeyName(data, position + 28, nameLength))
                            {
                                int payloadLength = (int)payloadLengthValue;
                                if (Crc32Ieee(data, position + 20, payloadLength) == ReadLe32(data, position + 16))
                                {
                                    string keyName = Encoding.ASCII.GetString(data, position + 28, nameLength);
                                    byte[] value = new byte[valueLength];
                                    Array.Copy(data, position + 28 + nameLength, value, 0, valueLength);
                                    records[keyName] = value;
                                }
                            }
                        }
                    }
                    position += totalLength;
                }
            }
            return foundHeader;
        }

        private static bool TryReadLegacyEnvironmentRecords(
            byte[] data,
            int start,
            int end,
            out Dictionary<string, byte[]> records)
        {
            records = new Dictionary<string, byte[]>(StringComparer.Ordinal);
            int position = start;
            while (position < end)
            {
                while (position < end && (data[position] < 0x20 || data[position] > 0x7E))
                    position++;
                int textStart = position;
                while (position < end && data[position] >= 0x20 && data[position] <= 0x7E)
                    position++;
                int textLength = position - textStart;
                if (textLength < 3)
                    continue;

                int equals = Array.IndexOf(data, (byte)'=', textStart, Math.Min(textLength, 65));
                if (equals <= textStart)
                    continue;
                int nameLength = equals - textStart;
                if (IsConfigKeyName(data, textStart, nameLength))
                {
                    string keyName = Encoding.ASCII.GetString(data, textStart, nameLength);
                    int valueStart = equals + 1;
                    int valueLength = textStart + textLength - valueStart;
                    byte[] value = new byte[valueLength];
                    Array.Copy(data, valueStart, value, 0, valueLength);
                    records[keyName] = value;
                }
            }
            return records.Count != 0;
        }

        private static string FormatPersistentConfigValue(byte[] value)
        {
            if (value.Length == 0)
                return "(empty)";
            if (value.Length <= 64 && IsPrintableAscii(value, 0, value.Length))
            {
                string text = Encoding.ASCII.GetString(value)
                    .Replace("\\", "\\\\")
                    .Replace("\"", "\\\"");
                return "\"" + text + "\"";
            }
            if (value.Length == 1)
                return value[0].ToString(CultureInfo.InvariantCulture) + " (uint8)";
            if (value.Length == 2)
                return ReadLe16(value, 0).ToString(CultureInfo.InvariantCulture) +
                    " (possible little-endian uint16)";
            if (value.Length == 4)
                return ReadLe32(value, 0).ToString(CultureInfo.InvariantCulture) +
                    " (possible little-endian uint32)";

            int shown = Math.Min(value.Length, 16);
            string hex = string.Concat(value.Take(shown)
                .Select(item => item.ToString("X2", CultureInfo.InvariantCulture)));
            if (shown != value.Length)
                hex += "… (+" + (value.Length - shown).ToString(CultureInfo.InvariantCulture) + " bytes)";
            return "0x" + hex;
        }

        private static bool IsConfigKeyName(byte[] data, int offset, int length)
        {
            if (length < 1 || length > 64 || offset < 0 || offset + length > data.Length)
                return false;
            for (int index = 0; index < length; index++)
            {
                byte value = data[offset + index];
                bool accepted = (value >= (byte)'a' && value <= (byte)'z') ||
                    (value >= (byte)'A' && value <= (byte)'Z') ||
                    (value >= (byte)'0' && value <= (byte)'9') ||
                    value == (byte)'_' || value == (byte)'-' || value == (byte)'.';
                if (!accepted)
                    return false;
            }
            return true;
        }

        private static bool IsHardwareLookingKeyName(string keyName)
        {
            string value = keyName.ToLowerInvariant();
            return value.Contains("gpio") ||
                value.Contains("pin_cfg") ||
                value.EndsWith("_pin", StringComparison.Ordinal) ||
                value.EndsWith("pin_pin", StringComparison.Ordinal) ||
                Regex.IsMatch(value, @"(^|[_-])pin([_-]|$)", RegexOptions.CultureInvariant);
        }

        private static uint Crc32Ieee(byte[] data, int offset, int length)
        {
            uint crc = 0xFFFFFFFF;
            for (int index = 0; index < length; index++)
            {
                crc ^= data[offset + index];
                for (int bit = 0; bit < 8; bit++)
                    crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320 : crc >> 1;
            }
            return crc ^ 0xFFFFFFFF;
        }

        private static int Align4(int value)
        {
            return (value + 3) & ~3;
        }

        private static DtbHeader TryParseHeader(byte[] data, int baseOffset)
        {
            if (baseOffset < 0 || baseOffset + 40 > data.Length)
                return null;
            if (ReadBe32(data, baseOffset) != FdtMagic)
                return null;

            uint totalSizeValue = ReadBe32(data, baseOffset + 4);
            uint structOffsetValue = ReadBe32(data, baseOffset + 8);
            uint stringsOffsetValue = ReadBe32(data, baseOffset + 12);
            uint reserveOffsetValue = ReadBe32(data, baseOffset + 16);
            uint versionValue = ReadBe32(data, baseOffset + 20);
            uint lastCompatibleValue = ReadBe32(data, baseOffset + 24);
            uint stringsSizeValue = ReadBe32(data, baseOffset + 32);
            uint structSizeValue = ReadBe32(data, baseOffset + 36);

            if (totalSizeValue < 40 || totalSizeValue > int.MaxValue)
                return null;
            int totalSize = (int)totalSizeValue;
            if (baseOffset > data.Length - totalSize)
                return null;
            if (structOffsetValue >= totalSizeValue || stringsOffsetValue >= totalSizeValue || reserveOffsetValue >= totalSizeValue)
                return null;
            if (structSizeValue > totalSizeValue - structOffsetValue)
                return null;
            if (stringsSizeValue > totalSizeValue - stringsOffsetValue)
                return null;
            if (versionValue < 16 || lastCompatibleValue > versionValue)
                return null;
            if (structOffsetValue > int.MaxValue || stringsOffsetValue > int.MaxValue || reserveOffsetValue > int.MaxValue ||
                versionValue > int.MaxValue || lastCompatibleValue > int.MaxValue || stringsSizeValue > int.MaxValue || structSizeValue > int.MaxValue)
                return null;

            return new DtbHeader
            {
                Base = baseOffset,
                TotalSize = totalSize,
                StructOffset = (int)structOffsetValue,
                StringsOffset = (int)stringsOffsetValue,
                ReserveOffset = (int)reserveOffsetValue,
                Version = (int)versionValue,
                LastCompatibleVersion = (int)lastCompatibleValue,
                StringsSize = (int)stringsSizeValue,
                StructSize = (int)structSizeValue,
            };
        }

        private static List<DtbHeader> FindDtbs(byte[] data)
        {
            List<DtbHeader> headers = new List<DtbHeader>();
            int position = 0;
            while (position <= data.Length - FdtMagicBytes.Length)
            {
                int found = IndexOf(data, FdtMagicBytes, position, data.Length);
                if (found < 0)
                    break;
                DtbHeader header = TryParseHeader(data, found);
                if (header != null)
                {
                    try
                    {
                        ParseTree(data, header);
                        headers.Add(header);
                        position = found + Math.Max(4, header.TotalSize);
                    }
                    catch
                    {
                        position = found + 4;
                    }
                }
                else
                {
                    position = found + 4;
                }
            }
            return headers;
        }

        private static Dictionary<string, Dictionary<string, DtbProperty>> ParseTree(byte[] data, DtbHeader header)
        {
            byte[] blob = new byte[header.TotalSize];
            Buffer.BlockCopy(data, header.Base, blob, 0, header.TotalSize);
            int offset = header.StructOffset;
            int stringsBase = header.StringsOffset;
            List<string> stack = new List<string>();
            Dictionary<string, Dictionary<string, DtbProperty>> nodes =
                new Dictionary<string, Dictionary<string, DtbProperty>>(StringComparer.Ordinal);
            nodes["/"] = new Dictionary<string, DtbProperty>(StringComparer.Ordinal);
            bool sawEnd = false;

            while (offset + 4 <= blob.Length)
            {
                uint token = ReadBe32(blob, offset);
                offset += 4;
                if (token == FdtBeginNode)
                {
                    string name = ReadCString(blob, offset, out int nextOffset);
                    offset = Align4(nextOffset);
                    if (!string.IsNullOrEmpty(name))
                        stack.Add(name);
                    string path = CurrentPath(stack);
                    if (!nodes.ContainsKey(path))
                        nodes[path] = new Dictionary<string, DtbProperty>(StringComparer.Ordinal);
                }
                else if (token == FdtEndNode)
                {
                    if (stack.Count != 0)
                        stack.RemoveAt(stack.Count - 1);
                }
                else if (token == FdtProp)
                {
                    if (offset + 8 > blob.Length)
                        throw new InvalidDataException("truncated FDT_PROP header");
                    uint lengthValue = ReadBe32(blob, offset);
                    uint nameOffsetValue = ReadBe32(blob, offset + 4);
                    offset += 8;
                    if (lengthValue > int.MaxValue || nameOffsetValue > int.MaxValue)
                        throw new InvalidDataException("oversized FDT property");
                    int length = (int)lengthValue;
                    int nameOffset = (int)nameOffsetValue;
                    if (length < 0 || offset > blob.Length - length)
                        throw new InvalidDataException("property extends beyond DTB");
                    byte[] raw = new byte[length];
                    if (length != 0)
                        Buffer.BlockCopy(blob, offset, raw, 0, length);
                    int valueOffset = header.Base + offset;
                    offset = Align4(offset + length);
                    string propertyName = ReadCString(blob, stringsBase + nameOffset, out _);
                    string path = CurrentPath(stack);
                    if (!nodes.ContainsKey(path))
                        nodes[path] = new Dictionary<string, DtbProperty>(StringComparer.Ordinal);
                    nodes[path][propertyName] = DecodeProperty(raw);
                    nodes[path][propertyName].ValueOffset = valueOffset;
                }
                else if (token == FdtNop)
                {
                    continue;
                }
                else if (token == FdtEnd)
                {
                    sawEnd = true;
                    break;
                }
                else
                {
                    throw new InvalidDataException("unknown FDT token 0x" + token.ToString("X8", CultureInfo.InvariantCulture));
                }
            }

            if (!sawEnd)
                throw new InvalidDataException("DTB structure has no FDT_END token");
            return nodes;
        }

        private static string CurrentPath(List<string> stack)
        {
            return stack.Count == 0 ? "/" : "/" + string.Join("/", stack);
        }

        private static string ReadCString(byte[] data, int offset, out int nextOffset)
        {
            if (offset < 0 || offset >= data.Length)
                throw new InvalidDataException("string offset outside DTB");
            int end = offset;
            while (end < data.Length && data[end] != 0)
                end++;
            if (end >= data.Length)
                throw new InvalidDataException("unterminated DTB string");
            nextOffset = end + 1;
            return Encoding.UTF8.GetString(data, offset, end - offset);
        }

        private static DtbProperty DecodeProperty(byte[] raw)
        {
            if (raw.Length == 0)
                return new DtbProperty { Value = true, Kind = "boolean", Raw = raw };

            if (raw[0] >= 32 && raw[0] < 127 && raw[raw.Length - 1] == 0)
            {
                List<string> parts = new List<string>();
                int start = 0;
                bool valid = true;
                for (int index = 0; index < raw.Length; index++)
                {
                    if (raw[index] != 0)
                        continue;
                    if (index == start || !IsPrintableAscii(raw, start, index - start))
                    {
                        valid = false;
                        break;
                    }
                    parts.Add(Encoding.UTF8.GetString(raw, start, index - start));
                    start = index + 1;
                }
                if (valid && start == raw.Length && parts.Count != 0)
                {
                    return new DtbProperty
                    {
                        Value = parts.Count == 1 ? (object)parts[0] : parts.ToArray(),
                        Kind = parts.Count == 1 ? "string" : "string-list",
                        Raw = raw,
                    };
                }
            }

            if ((raw.Length & 3) == 0)
            {
                uint[] cells = new uint[raw.Length / 4];
                for (int index = 0; index < cells.Length; index++)
                    cells[index] = ReadBe32(raw, index * 4);
                return new DtbProperty
                {
                    Value = cells.Length == 1 ? (object)cells[0] : cells,
                    Kind = cells.Length == 1 ? "u32" : "u32-list",
                    Raw = raw,
                };
            }

            return new DtbProperty
            {
                Value = BitConverter.ToString(raw).Replace("-", string.Empty),
                Kind = "bytes",
                Raw = raw,
            };
        }

        private static bool IsPrintableAscii(byte[] data, int offset, int length)
        {
            if (length <= 0)
                return false;
            for (int index = offset; index < offset + length; index++)
            {
                byte value = data[index];
                if (value != 9 && value != 10 && value != 13 && (value < 32 || value >= 127))
                    return false;
            }
            return true;
        }

        private static object PropertyValue(
            Dictionary<string, Dictionary<string, DtbProperty>> nodes,
            string path,
            string propertyName)
        {
            if (!nodes.TryGetValue(path, out Dictionary<string, DtbProperty> properties))
                return null;
            if (!properties.TryGetValue(propertyName, out DtbProperty property))
                return null;
            return property.Value;
        }

        private static string AsString(object value)
        {
            if (value is string text)
                return text;
            if (value is string[] values)
                return string.Join(",", values);
            return null;
        }

        private static int? ScalarPin(object value, int unusedSentinel)
        {
            int converted;
            if (value is uint unsignedValue && unsignedValue <= int.MaxValue)
                converted = (int)unsignedValue;
            else if (value is int signedValue)
                converted = signedValue;
            else
                return null;
            if (converted < 0 || converted > 63 || converted == unusedSentinel)
                return null;
            return converted;
        }

        private static List<int> IntList(object value)
        {
            if (value is uint[] unsignedValues)
                return unsignedValues.Where(item => item <= int.MaxValue).Select(item => (int)item).ToList();
            if (value is int[] signedValues)
                return signedValues.ToList();
            return new List<int>();
        }

        private static string IdentifySchema(Dictionary<string, Dictionary<string, DtbProperty>> nodes)
        {
            if (nodes.ContainsKey("/config_gpio"))
                return "product-specific /config_gpio";
            if (nodes.ContainsKey("/light_config"))
                return "product lighting configuration";
            if (nodes.ContainsKey("/gpio") && nodes.ContainsKey("/pwm"))
                return "generic SDK peripheral tree";
            return "unclassified DTB";
        }

        private static void ExtractConfigGpioFindings(
            AnalysisResult result,
            Dictionary<string, Dictionary<string, DtbProperty>> nodes,
            int unusedSentinel)
        {
            int? wifiPin = ScalarPin(PropertyValue(nodes, "/config_gpio", "wifi_led_pin"), unusedSentinel);
            if (wifiPin.HasValue)
            {
                AddFinding(result, wifiPin.Value, "Wi-Fi/status LED", Confidence.High,
                    "DTB /config_gpio", "wifi_led_pin", false, Proof.Other, "wifi_led_pin", property: nodes["/config_gpio"]["wifi_led_pin"]);
            }

            HashSet<int> retainedChannels = new HashSet<int>();
            if (nodes.TryGetValue("/config_gpio/config_channel", out Dictionary<string, DtbProperty> channelProperties))
            {
                foreach (KeyValuePair<string, DtbProperty> pair in channelProperties.OrderBy(item => item.Key, StringComparer.Ordinal))
                {
                    Match match = Regex.Match(pair.Key, "^channel(\\d+)_pin$", RegexOptions.CultureInvariant);
                    if (!match.Success)
                        continue;
                    if (!int.TryParse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int channel) || channel == int.MaxValue)
                        continue;
                    int? pin = ScalarPin(pair.Value.Value, unusedSentinel);
                    if (!pin.HasValue)
                        continue;

                    if (pin.Value > 22)
                    {
                        AddDiagnostic(result, "Skipped out-of-range channel pin for " + pair.Key + ".");
                        continue;
                    }
                    retainedChannels.Add(channel);
                    AddFinding(result, pin.Value,
                        "Firmware-configured output channel " + (channel + 1).ToString(CultureInfo.InvariantCulture),
                        Confidence.High,
                        "DTB /config_gpio/config_channel",
                        pair.Key + "; PCB population not proven by DTB",
                        false, Proof.NamedOutput, pair.Key, property: pair.Value);
                }
            }

            if (retainedChannels.Count > 0)
            {
                var slots = retainedChannels.OrderBy(x => x).Select(x => (x + 1).ToString(CultureInfo.InvariantCulture));
                result.Notes.Add("DTB output slots with GPIOs (" + retainedChannels.Count + "): " +
                    string.Join(", ", slots) + ". Active channel count unknown. Matching keys can be part of the same variant table.");
            }

            if (nodes.TryGetValue("/config_gpio/config_key", out Dictionary<string, DtbProperty> keyProperties))
            {
                foreach (KeyValuePair<string, DtbProperty> pair in keyProperties.OrderBy(item => item.Key, StringComparer.Ordinal))
                {
                    Match match = Regex.Match(pair.Key, "^key(\\d+)_pin$", RegexOptions.CultureInvariant);
                    if (!match.Success)
                        continue;
                    if (!int.TryParse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int keyIndex) || keyIndex == int.MaxValue)
                        continue;
                    int? pin = ScalarPin(pair.Value.Value, unusedSentinel);
                    if (!pin.HasValue)
                        continue;

                    bool paired = retainedChannels.Contains(keyIndex);
                    AddFinding(result, pin.Value,
                        "Firmware-configured key/input " + (keyIndex + 1).ToString(CultureInfo.InvariantCulture),
                        paired || keyIndex == 0 ? Confidence.High : Confidence.Medium,
                        "DTB /config_gpio/config_key",
                        pair.Key + (paired ? "; paired with output channel" : "; precise button/toggle role unresolved"),
                        false, Proof.Other, pair.Key, property: pair.Value);
                }
            }

            ExtractLedGroup(result, nodes, "/config_gpio/config_led", "led", "Indicator LED", unusedSentinel, false);
            ExtractLedGroup(result, nodes, "/config_gpio/config_channel_led", "channel", "Channel indicator LED", unusedSentinel, true);

            AddNamedPin(result, nodes, "/config_gpio", "cf_pin", unusedSentinel,
                "BL0937 CF metering input", Confidence.High, "DTB /config_gpio metering", Proof.Meter);
            AddNamedPin(result, nodes, "/config_gpio", "cf1_pin", unusedSentinel,
                "BL0937 CF1 metering input", Confidence.High, "DTB /config_gpio metering", Proof.Meter);
            AddNamedPin(result, nodes, "/config_gpio", "sel_pin", unusedSentinel,
                "BL0937 SEL output", Confidence.High, "DTB /config_gpio metering", Proof.Meter);

            if (nodes.TryGetValue("/config_gpio/config_lr_channel", out Dictionary<string, DtbProperty> latchingProperties))
            {
                for (int channel = 0; channel < 8; channel++)
                {
                    string onName = "lr_channel" + channel.ToString(CultureInfo.InvariantCulture) + "_on_pin";
                    string offName = "lr_channel" + channel.ToString(CultureInfo.InvariantCulture) + "_off_pin";
                    if (latchingProperties.TryGetValue(onName, out DtbProperty onProperty))
                    {
                        int? pin = ScalarPin(onProperty.Value, unusedSentinel);
                        if (pin.HasValue)
                            AddFinding(result, pin.Value,
                                "Latching relay channel " + (channel + 1).ToString(CultureInfo.InvariantCulture) + " (ON field)",
                                Confidence.High,
                                "DTB /config_gpio/config_lr_channel",
                                onName,
                                false, Proof.Other, onName, property: onProperty);
                    }
                    if (latchingProperties.TryGetValue(offName, out DtbProperty offProperty))
                    {
                        int? pin = ScalarPin(offProperty.Value, unusedSentinel);
                        if (pin.HasValue)
                            AddFinding(result, pin.Value,
                                "Latching relay channel " + (channel + 1).ToString(CultureInfo.InvariantCulture) + " (OFF field)",
                                Confidence.High,
                                "DTB /config_gpio/config_lr_channel",
                                offName,
                                false, Proof.Other, offName, property: offProperty);
                    }
                }
            }

            AddNamedPin(result, nodes, "/config_gpio", "all_on_off_pin", unusedSentinel,
                "All-on/all-off input", Confidence.High, "DTB /config_gpio");
            AddNamedPin(result, nodes, "/config_gpio", "backlight_pin", unusedSentinel,
                "Backlight output", Confidence.High, "DTB /config_gpio");

            AddNamedPin(result, nodes, "/config_gpio/config_log", "log_tx_pin", unusedSentinel,
                "Firmware log UART TX", Confidence.High, "DTB /config_gpio/config_log", Proof.Log);
            AddNamedPin(result, nodes, "/config_gpio/config_log", "log_rx_pin", unusedSentinel,
                "Firmware log UART RX", Confidence.High, "DTB /config_gpio/config_log", Proof.Log);
        }

        private static void ExtractLedGroup(
            AnalysisResult result,
            Dictionary<string, Dictionary<string, DtbProperty>> nodes,
            string path,
            string prefix,
            string description,
            int unusedSentinel,
            bool channelLed)
        {
            if (!nodes.TryGetValue(path, out Dictionary<string, DtbProperty> properties))
                return;
            foreach (KeyValuePair<string, DtbProperty> pair in properties.OrderBy(item => item.Key, StringComparer.Ordinal))
            {
                string pattern = channelLed ? "^channel(\\d+)_led_pin$" : "^led(\\d+)_pin$";
                Match match = Regex.Match(pair.Key, pattern, RegexOptions.CultureInvariant);
                if (!match.Success)
                    continue;
                if (!int.TryParse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int index) || index == int.MaxValue)
                    continue;
                int? pin = ScalarPin(pair.Value.Value, unusedSentinel);
                if (!pin.HasValue)
                    continue;
                AddFinding(result, pin.Value,
                    description + " " + (index + 1).ToString(CultureInfo.InvariantCulture),
                    Confidence.High,
                    path,
                    pair.Key,
                    false, Proof.Other, pair.Key, property: pair.Value);
            }
        }

        private static void AddNamedPin(
            AnalysisResult result,
            Dictionary<string, Dictionary<string, DtbProperty>> nodes,
            string path,
            string propertyName,
            int unusedSentinel,
            string function,
            Confidence confidence,
            string source, Proof kind = Proof.Other)
        {
            int? pin = ScalarPin(PropertyValue(nodes, path, propertyName), unusedSentinel);
            if (pin.HasValue)
                AddFinding(result, pin.Value, function, confidence, source, propertyName, false, kind, propertyName, property: nodes[path][propertyName]);
        }

        private static void ExtractLightingPinUseClues(
            AnalysisResult result,
            Dictionary<string, Dictionary<string, DtbProperty>> nodes,
            int unusedSentinel)
        {
            List<int> pins = IntList(PropertyValue(nodes, "/water_lamp", "pin_cfg"));
            List<int> validPins = pins.Where(pin => pin >= 0 && pin <= 63 && pin != unusedSentinel).Distinct().ToList();
            if (validPins.Count != 0)
                AddDiagnostic(result, "Firmware lighting metadata: /water_lamp pin_cfg contains [" +
                    string.Join(",", validPins) + "]; roles and positional order are unresolved.");
            string output = AsString(PropertyValue(nodes, "/light_config", "output_chl"));
            if (!string.IsNullOrWhiteSpace(output))
                result.Notes.Add("light_config output_chl=" + output + "; water_lamp pin_cfg is not treated as a positional output map for the lighting driver.");
        }

        private static void ExtractGenericGpioClues(
            AnalysisResult result,
            Dictionary<string, Dictionary<string, DtbProperty>> nodes,
            int unusedSentinel)
        {
            foreach (KeyValuePair<string, Dictionary<string, DtbProperty>> node in nodes.OrderBy(item => item.Key, StringComparer.Ordinal))
            {
                if (!node.Key.StartsWith("/gpio/gpio", StringComparison.Ordinal) || node.Key.Count(character => character == '/') != 2)
                    continue;
                int? pin = ScalarPin(GetProperty(node.Value, "pin"), unusedSentinel);
                if (!pin.HasValue)
                    continue;
                string feature = AsString(GetProperty(node.Value, "feature")) ?? "GPIO";
                string mode = AsString(GetProperty(node.Value, "mode"));
                string status = AsString(GetProperty(node.Value, "status"));
                string function = "Generic SDK " + feature + " declaration";
                string evidence = node.Key + (string.IsNullOrWhiteSpace(mode) ? string.Empty : "; mode=" + mode) +
                    (string.IsNullOrWhiteSpace(status) ? string.Empty : "; status=" + status);
                AddDiagnostic(result, "Generic DTB /gpio: " + function + " uses pin=" +
                    pin.Value.ToString(CultureInfo.InvariantCulture) + "; " + evidence + "; not counted as product wiring.");
            }
        }

        private static void ExtractGenericPeripheralClues(
            AnalysisResult result,
            Dictionary<string, Dictionary<string, DtbProperty>> nodes,
            int unusedSentinel)
        {
            ExtractSimplePinNode(result, nodes, "/ir/rx", "IR receiver DTB declaration", unusedSentinel);
            ExtractSimplePinNode(result, nodes, "/ir/tx", "IR transmitter DTB declaration", unusedSentinel);

            foreach (KeyValuePair<string, Dictionary<string, DtbProperty>> node in nodes.OrderBy(item => item.Key, StringComparer.Ordinal))
            {
                if (!node.Key.EndsWith("/pin", StringComparison.Ordinal))
                    continue;
                string family;
                if (node.Key.StartsWith("/uart/", StringComparison.Ordinal)) family = "UART";
                else if (node.Key.StartsWith("/spi/", StringComparison.Ordinal)) family = "SPI";
                else if (node.Key.StartsWith("/i2c/", StringComparison.Ordinal)) family = "I2C";
                else if (node.Key.StartsWith("/i2s/", StringComparison.Ordinal)) family = "I2S";
                else continue;

                string parent = node.Key.Substring(0, node.Key.Length - 4);
                string status = AsString(PropertyValue(nodes, parent, "status"));
                if (!string.Equals(status, "okay", StringComparison.OrdinalIgnoreCase))
                    continue;

                foreach (KeyValuePair<string, DtbProperty> property in node.Value)
                {
                    int? pin = ScalarPin(property.Value.Value, unusedSentinel);
                    if (!pin.HasValue)
                        continue;
                    AddDiagnostic(result, "Generic DTB peripheral: " + family + " " +
                        property.Key.ToUpperInvariant() + " declares pin=" +
                        pin.Value.ToString(CultureInfo.InvariantCulture) + " at " +
                        node.Key + ":" + property.Key + "; not counted as product wiring.");
                }
            }

            if (nodes.TryGetValue("/pwm", out _))
            {
                foreach (KeyValuePair<string, Dictionary<string, DtbProperty>> node in nodes.OrderBy(item => item.Key, StringComparer.Ordinal))
                {
                    if (!node.Key.StartsWith("/pwm/pwm@", StringComparison.Ordinal))
                        continue;
                    string status = AsString(GetProperty(node.Value, "status"));
                    if (!string.Equals(status, "okay", StringComparison.OrdinalIgnoreCase))
                        continue;
                    int? pin = ScalarPin(GetProperty(node.Value, "pin"), unusedSentinel);
                    if (!pin.HasValue)
                        continue;
                    object idValue = GetProperty(node.Value, "id");
                    AddDiagnostic(result, "Generic DTB /pwm: " + node.Key + " declares pin=" +
                        pin.Value.ToString(CultureInfo.InvariantCulture) + "; id=" +
                        FormatScalar(idValue) + "; not counted as product wiring.");
                }
            }
        }

        private static void ExtractSimplePinNode(
            AnalysisResult result,
            Dictionary<string, Dictionary<string, DtbProperty>> nodes,
            string path,
            string function,
            int unusedSentinel)
        {
            string status = AsString(PropertyValue(nodes, path, "status"));
            if (!string.Equals(status, "okay", StringComparison.OrdinalIgnoreCase))
                return;
            int? pin = ScalarPin(PropertyValue(nodes, path, "pin"), unusedSentinel);
            if (pin.HasValue)
                AddDiagnostic(result, "Generic DTB peripheral: " + function + " uses pin=" +
                    pin.Value.ToString(CultureInfo.InvariantCulture) + " at " + path +
                    "; not counted as product wiring.");
        }

        private static object GetProperty(Dictionary<string, DtbProperty> properties, string name)
        {
            return properties.TryGetValue(name, out DtbProperty value) ? value.Value : null;
        }

        private static string FormatScalar(object value)
        {
            if (value == null)
                return "?";
            if (value is uint unsignedValue)
                return unsignedValue.ToString(CultureInfo.InvariantCulture);
            if (value is int signedValue)
                return signedValue.ToString(CultureInfo.InvariantCulture);
            return value.ToString();
        }

        private static List<string> DiscoverProductIds(byte[] data)
        {
            List<string> found = new List<string>();
            byte[] directMarker = Bytes("dh_pid");
            int position = 0;
            while (position <= data.Length - directMarker.Length)
            {
                int index = IndexOf(data, directMarker, position, data.Length);
                if (index < 0)
                    break;
                int start = index + directMarker.Length;
                StringBuilder token = new StringBuilder();
                for (int cursor = start; cursor < data.Length && cursor < start + 32; cursor++)
                {
                    byte characterValue = data[cursor];
                    if (!IsProductIdCharacter(characterValue))
                        break;
                    token.Append((char)characterValue);
                }
                string value = token.ToString().TrimEnd('_', '-');
                if (value.Length >= 4 && !found.Contains(value))
                    found.Add(value);
                position = index + directMarker.Length;
            }
            if (found.Count != 0)
                return found.Take(8).ToList();

            byte[] fallbackMarker = Bytes("device_product_id");
            position = 0;
            HashSet<string> rejected = new HashSet<string>(StringComparer.Ordinal)
            {
                "device_product_id", "product_id", "user_token", "firmware_version",
                "restart_reason", "lib_ota", "device_id", "product_key",
            };
            while (position <= data.Length - fallbackMarker.Length)
            {
                int index = IndexOf(data, fallbackMarker, position, data.Length);
                if (index < 0)
                    break;
                int regionEnd = Math.Min(data.Length, index + 256);
                int cursor = index;
                while (cursor < regionEnd)
                {
                    while (cursor < regionEnd && data[cursor] == 0)
                        cursor++;
                    int start = cursor;
                    while (cursor < regionEnd && IsProductIdCharacter(data[cursor]))
                        cursor++;
                    int length = cursor - start;
                    if (length >= 5 && length <= 16 && (cursor == regionEnd || data[cursor] == 0))
                    {
                        string value = Encoding.ASCII.GetString(data, start, length);
                        if (!rejected.Contains(value) && !found.Contains(value))
                            found.Add(value);
                    }
                    cursor++;
                }
                position = index + fallbackMarker.Length;
            }
            return found.Take(8).ToList();
        }

        private static bool IsProductIdCharacter(byte value)
        {
            return (value >= (byte)'A' && value <= (byte)'Z') ||
                   (value >= (byte)'a' && value <= (byte)'z') ||
                   (value >= (byte)'0' && value <= (byte)'9') ||
                   value == (byte)'_' || value == (byte)'-';
        }

        private static List<string> DiscoverMarkers(byte[] data)
        {
            List<string> markers = new List<string>();
            foreach (KeyValuePair<string, byte[][]> entry in ApplicationMarkers)
            {
                if (entry.Value.Any(needle => IndexOf(data, needle, 0, data.Length) >= 0))
                    markers.Add(entry.Key);
            }
            return markers;
        }

        private static int SignExtend(uint value, int bits)
        {
            uint sign = 1u << (bits - 1);
            uint mask = bits == 32 ? uint.MaxValue : ((1u << bits) - 1u);
            value &= mask;
            return unchecked((int)((value ^ sign) - sign));
        }

        private static RvInstruction DecodeRvc(ushort halfword, int offset)
        {
            int quadrant = halfword & 0x3;
            int funct3 = (halfword >> 13) & 0x7;
            RvInstruction instruction = new RvInstruction { Offset = offset, Size = 2, Raw = halfword };

            if (quadrant == 0 && funct3 == 0 && ((halfword >> 5) & 0xFF) != 0)
            {
                instruction.Kind = "addi";
                instruction.Rd = 8 + ((halfword >> 2) & 0x7);
                instruction.Rs1 = 2;
                instruction.Imm =
                    (((halfword >> 7) & 0xF) << 6) |
                    (((halfword >> 11) & 0x3) << 4) |
                    (((halfword >> 5) & 1) << 3) |
                    (((halfword >> 6) & 1) << 2);
            }
            else if (quadrant == 1 && funct3 == 0)
            {
                int rd = (halfword >> 7) & 0x1F;
                uint immediateBits = (uint)((((halfword >> 12) & 1) << 5) | ((halfword >> 2) & 0x1F));
                instruction.Kind = "addi";
                instruction.Rd = rd;
                instruction.Rs1 = rd;
                instruction.Imm = SignExtend(immediateBits, 6);
            }
            else if (quadrant == 1 && funct3 == 2)
            {
                int rd = (halfword >> 7) & 0x1F;
                uint immediateBits = (uint)((((halfword >> 12) & 1) << 5) | ((halfword >> 2) & 0x1F));
                instruction.Kind = "li";
                instruction.Rd = rd;
                instruction.Rs1 = 0;
                instruction.Imm = SignExtend(immediateBits, 6);
            }
            else if (quadrant == 1 && funct3 == 3)
            {
                int rd = (halfword >> 7) & 0x1F;
                if (rd != 0 && rd != 2)
                {
                    uint immediateBits = (uint)((((halfword >> 12) & 1) << 17) | (((halfword >> 2) & 0x1F) << 12));
                    instruction.Kind = "lui";
                    instruction.Rd = rd;
                    instruction.Imm = SignExtend(immediateBits, 18);
                }
                else
                {
                    instruction.Rd = rd;
                }
            }
            else if (quadrant == 2 && funct3 == 4)
            {
                int rd = (halfword >> 7) & 0x1F;
                int rs2 = (halfword >> 2) & 0x1F;
                int bit12 = (halfword >> 12) & 1;
                if (bit12 == 0 && rs2 != 0)
                {
                    instruction.Kind = "mv";
                    instruction.Rd = rd;
                    instruction.Rs1 = rs2;
                }
                else if (bit12 == 1 && rs2 != 0)
                {
                    instruction.Kind = "add";
                    instruction.Rd = rd;
                    instruction.Rs1 = rd;
                    instruction.Rs2 = rs2;
                }
                else if (bit12 == 0 && rs2 == 0)
                {
                    instruction.Kind = "jr";
                    instruction.Rs1 = rd;
                    instruction.Control = true;
                }
                else
                {
                    instruction.Kind = "jalr";
                    instruction.Rs1 = rd;
                    instruction.Control = true;
                    instruction.Call = rd != 0;
                }
            }
            else if (quadrant == 2 && funct3 == 0)
            {
                int rd = (halfword >> 7) & 0x1F;
                uint immediateBits = (uint)((((halfword >> 12) & 1) << 5) | ((halfword >> 2) & 0x1F));
                instruction.Kind = "slli";
                instruction.Rd = rd;
                instruction.Rs1 = rd;
                instruction.Imm = (int)immediateBits;
            }
            else if (quadrant == 1 && funct3 == 4 && ((halfword >> 10) & 0x3) == 2)
            {
                int rd = 8 + ((halfword >> 7) & 0x7);
                uint immediateBits = (uint)((((halfword >> 12) & 1) << 5) | ((halfword >> 2) & 0x1F));
                instruction.Kind = "andi";
                instruction.Rd = rd;
                instruction.Rs1 = rd;
                instruction.Imm = SignExtend(immediateBits, 6);
            }
            else if (quadrant == 1 && (funct3 == 1 || funct3 == 5))
            {
                uint immediateBits = (uint)(
                    (((halfword >> 12) & 1) << 11) |
                    (((halfword >> 11) & 1) << 4) |
                    (((halfword >> 9) & 0x3) << 8) |
                    (((halfword >> 8) & 1) << 10) |
                    (((halfword >> 7) & 1) << 6) |
                    (((halfword >> 6) & 1) << 7) |
                    (((halfword >> 3) & 0x7) << 1) |
                    (((halfword >> 2) & 1) << 5));
                int immediate = SignExtend(immediateBits, 12);
                instruction.Kind = funct3 == 1 ? "jal" : "j";
                instruction.Target = offset + immediate;
                instruction.Control = true;
                instruction.Call = funct3 == 1;
            }
            else if (quadrant == 1 && (funct3 == 6 || funct3 == 7))
            {
                instruction.Kind = "branch";
                instruction.Rs1 = 8 + ((halfword >> 7) & 0x7);
                instruction.Rs2 = 0;
                instruction.BranchKind = funct3 == 6 ? "eq" : "ne";
                uint immediateBits = (uint)(
                    (((halfword >> 12) & 1) << 8) |
                    (((halfword >> 10) & 0x3) << 3) |
                    (((halfword >> 5) & 0x3) << 6) |
                    (((halfword >> 3) & 0x3) << 1) |
                    (((halfword >> 2) & 1) << 5));
                instruction.Target = offset + SignExtend(immediateBits, 9);
                instruction.Control = true;
            }
            else
            {
                if (quadrant == 0 && funct3 == 2)
                {
                    instruction.Kind = "load";
                    instruction.Rd = 8 + ((halfword >> 2) & 0x7);
                    instruction.Rs1 = 8 + ((halfword >> 7) & 0x7);
                    instruction.Imm = (((halfword >> 10) & 0x7) << 3) |
                        (((halfword >> 6) & 1) << 2) |
                        (((halfword >> 5) & 1) << 6);
                }
                else if (quadrant == 2 && funct3 == 2)
                {
                    instruction.Kind = "load";
                    instruction.Rd = (halfword >> 7) & 0x1F;
                    instruction.Rs1 = 2;
                    instruction.Imm = (((halfword >> 12) & 1) << 5) |
                        (((halfword >> 4) & 0x7) << 2) |
                        (((halfword >> 2) & 0x3) << 6);
                }
                else if (quadrant == 0 && funct3 == 6)
                {
                    instruction.Kind = "store";
                    instruction.Rs1 = 8 + ((halfword >> 7) & 0x7);
                    instruction.Rs2 = 8 + ((halfword >> 2) & 0x7);
                    instruction.Imm = (((halfword >> 10) & 0x7) << 3) |
                        (((halfword >> 6) & 1) << 2) |
                        (((halfword >> 5) & 1) << 6);
                    instruction.StoreWidth = 4;
                }
                else if (quadrant == 2 && funct3 == 6)
                {
                    instruction.Kind = "store";
                    instruction.Rs1 = 2;
                    instruction.Rs2 = (halfword >> 2) & 0x1F;
                    instruction.Imm = (((halfword >> 9) & 0xF) << 2) |
                        (((halfword >> 7) & 0x3) << 6);
                    instruction.StoreWidth = 4;
                }
            }
            return instruction;
        }

        private static RvInstruction DecodeRv32(uint word, int offset)
        {
            int opcode = (int)(word & 0x7F);
            int rd = (int)((word >> 7) & 0x1F);
            int funct3 = (int)((word >> 12) & 0x7);
            int rs1 = (int)((word >> 15) & 0x1F);
            int rs2 = (int)((word >> 20) & 0x1F);
            RvInstruction instruction = new RvInstruction { Offset = offset, Size = 4, Raw = word };

            if (opcode == 0x13 && funct3 == 0)
            {
                int immediate = SignExtend((word >> 20) & 0xFFF, 12);
                instruction.Kind = rs1 == 0 ? "li" : "addi";
                instruction.Rd = rd;
                instruction.Rs1 = rs1;
                instruction.Imm = immediate;
            }
            else if (opcode == 0x37)
            {
                instruction.Kind = "lui";
                instruction.Rd = rd;
                instruction.Imm = unchecked((int)(word & 0xFFFFF000));
            }
            else if (opcode == 0x17)
            {
                instruction.Kind = "auipc";
                instruction.Rd = rd;
                instruction.Imm = unchecked((int)(word & 0xFFFFF000));
            }
            else if (opcode == 0x6F)
            {
                uint immediateBits =
                    (((word >> 31) & 1) << 20) |
                    (((word >> 12) & 0xFF) << 12) |
                    (((word >> 20) & 1) << 11) |
                    (((word >> 21) & 0x3FF) << 1);
                int immediate = SignExtend(immediateBits, 21);
                instruction.Kind = rd == 0 ? "j" : "jal";
                instruction.Rd = rd;
                instruction.Target = offset + immediate;
                instruction.Control = true;
                instruction.Call = rd == 1;
            }
            else if (opcode == 0x67)
            {
                instruction.Kind = "jalr";
                instruction.Rd = rd;
                instruction.Rs1 = rs1;
                instruction.Imm = SignExtend((word >> 20) & 0xFFF, 12);
                instruction.Control = true;
                instruction.Call = rd == 1;
            }
            else if (opcode == 0x63)
            {
                instruction.Kind = "branch";
                instruction.Rs1 = rs1;
                instruction.Rs2 = rs2;
                instruction.BranchKind = funct3 == 0 ? "eq" :
                    funct3 == 1 ? "ne" :
                    funct3 == 4 ? "lt" :
                    funct3 == 5 ? "ge" :
                    funct3 == 6 ? "ltu" :
                    funct3 == 7 ? "geu" : null;
                uint immediateBits =
                    (((word >> 31) & 1) << 12) |
                    (((word >> 7) & 1) << 11) |
                    (((word >> 25) & 0x3F) << 5) |
                    (((word >> 8) & 0xF) << 1);
                instruction.Target = offset + SignExtend(immediateBits, 13);
                instruction.Control = true;
            }
            else if (opcode == 0x23)
            {
                uint immediateBits = (((word >> 25) & 0x7F) << 5) | ((word >> 7) & 0x1F);
                instruction.Kind = "store";
                instruction.Rs1 = rs1;
                instruction.Rs2 = rs2;
                instruction.Imm = SignExtend(immediateBits, 12);
                if (funct3 == 0) instruction.StoreWidth = 1;
                else if (funct3 == 1) instruction.StoreWidth = 2;
                else if (funct3 == 2) instruction.StoreWidth = 4;
            }
            else if (opcode == 0x03)
            {
                instruction.Kind = "load";
                instruction.Rd = rd;
                instruction.Rs1 = rs1;
                instruction.Imm = SignExtend((word >> 20) & 0xFFF, 12);
            }
            else if (opcode == 0x13 && funct3 == 7)
            {
                instruction.Kind = "andi";
                instruction.Rd = rd;
                instruction.Rs1 = rs1;
                instruction.Imm = SignExtend((word >> 20) & 0xFFF, 12);
            }
            else if (opcode == 0x13 && funct3 == 1)
            {
                instruction.Kind = "slli";
                instruction.Rd = rd;
                instruction.Rs1 = rs1;
                instruction.Imm = (int)((word >> 20) & 0x1F);
            }
            else if (opcode == 0x33 && funct3 == 1)
            {
                instruction.Kind = "sll";
                instruction.Rd = rd;
                instruction.Rs1 = rs1;
                instruction.Rs2 = rs2;
            }
            else if (opcode == 0x33 || opcode == 0x1B || opcode == 0x73)
            {
                instruction.Kind = "other";
                instruction.Rd = rd;
                instruction.Rs1 = rs1;
                instruction.Rs2 = rs2;
            }
            return instruction;
        }

        private static List<RvInstruction> DecodeRiscV(byte[] data, int start, int end)
        {
            List<RvInstruction> instructions = new List<RvInstruction>();
            int offset = Math.Max(0, start & ~1);
            end = Math.Min(end, data.Length);
            while (offset + 2 <= end)
            {
                ushort halfword = ReadLe16(data, offset);
                RvInstruction instruction;
                if ((halfword & 0x3) != 0x3)
                {
                    instruction = DecodeRvc(halfword, offset);
                }
                else if (offset + 4 <= end)
                {
                    instruction = DecodeRv32(ReadLe32(data, offset), offset);
                }
                else
                {
                    break;
                }
                instructions.Add(instruction);
                offset += instruction.Size;
            }
            return instructions;
        }

        private static int?[] RecoverCallArguments(List<RvInstruction> instructions, int index, int limit = 36)
        {
            int[] registers = { 10, 11, 12, 13 };
            Dictionary<int, int> sourceRegisters = registers.ToDictionary(item => item, item => item);
            Dictionary<int, int> adjustments = registers.ToDictionary(item => item, item => 0);
            Dictionary<int, int?> values = registers.ToDictionary(item => item, item => (int?)null);
            HashSet<int> dead = new HashSet<int>();

            int first = Math.Max(0, index - limit);
            for (int previous = index - 1; previous >= first; previous--)
            {
                RvInstruction instruction = instructions[previous];
                if (instruction.Control)
                    break;
                if (!instruction.Rd.HasValue)
                    continue;
                int destination = instruction.Rd.Value;
                List<int> dependants = registers
                    .Where(argument => !dead.Contains(argument) && sourceRegisters[argument] == destination)
                    .ToList();
                if (dependants.Count == 0)
                    continue;

                if ((instruction.Kind == "li" || instruction.Kind == "lui") && instruction.Imm.HasValue)
                {
                    foreach (int argument in dependants)
                    {
                        values[argument] = instruction.Imm.Value + adjustments[argument];
                        dead.Add(argument);
                    }
                }
                else if (instruction.Kind == "mv" && instruction.Rs1.HasValue)
                {
                    foreach (int argument in dependants)
                        sourceRegisters[argument] = instruction.Rs1.Value;
                }
                else if (instruction.Kind == "addi" && instruction.Rs1.HasValue && instruction.Imm.HasValue)
                {
                    foreach (int argument in dependants)
                    {
                        if (instruction.Rs1.Value == 0)
                        {
                            values[argument] = instruction.Imm.Value + adjustments[argument];
                            dead.Add(argument);
                        }
                        else
                        {
                            sourceRegisters[argument] = instruction.Rs1.Value;
                            adjustments[argument] += instruction.Imm.Value;
                        }
                    }
                }
                else
                {
                    foreach (int argument in dependants)
                        dead.Add(argument);
                }

                if (dead.Count == registers.Length)
                    break;
            }

            return registers.Select(argument => values[argument]).ToArray();
        }

        private static List<CallRecord> CollectDirectCalls(List<RvInstruction> instructions)
        {
            List<CallRecord> calls = new List<CallRecord>();
            for (int index = 0; index < instructions.Count; index++)
            {
                RvInstruction instruction = instructions[index];
                if (!instruction.Call || !instruction.Target.HasValue)
                    continue;
                calls.Add(new CallRecord
                {
                    Offset = instruction.Offset,
                    Target = instruction.Target.Value,
                    Args = RecoverCallArguments(instructions, index),
                    InstructionIndex = index,
                });
            }
            return calls;
        }

        private static List<CallRecord> CollectDirectTransfers(List<RvInstruction> instructions)
        {
            List<CallRecord> transfers = new List<CallRecord>();
            if (instructions.Count == 0)
                return transfers;
            int start = instructions[0].Offset;
            int end = instructions[instructions.Count - 1].Offset + instructions[instructions.Count - 1].Size;
            for (int index = 0; index < instructions.Count; index++)
            {
                RvInstruction instruction = instructions[index];
                bool isFarTail = instruction.Kind == "j" && instruction.Target.HasValue &&
                    Math.Abs((long)instruction.Target.Value - instruction.Offset) > 0x100;
                if ((!instruction.Call && !isFarTail) || !instruction.Target.HasValue ||
                    instruction.Target.Value < start || instruction.Target.Value >= end)
                {
                    continue;
                }
                transfers.Add(new CallRecord
                {
                    Offset = instruction.Offset,
                    Target = instruction.Target.Value,
                    Args = RecoverCallArguments(instructions, index),
                    InstructionIndex = index,
                });
            }
            return transfers;
        }

        private static int FunctionEntryForOffset(List<int> entries, int offset)
        {
            int position = entries.BinarySearch(offset);
            if (position >= 0)
                return entries[position];
            position = ~position - 1;
            return position >= 0 ? entries[position] : -1;
        }

        private static bool IsReturn(RvInstruction instruction)
        {
            return (instruction.Kind == "jr" && instruction.Rs1 == 1) ||
                (instruction.Kind == "jalr" && instruction.Rd == 0 && instruction.Rs1 == 1);
        }

        private static HashSet<string> ClassifyGpioPrimitive(
            List<RvInstruction> instructions,
            int startIndex,
            int endIndex)
        {
            // BL602 GLB GPIO input is at 0x40000180 and the read/modify/write
            // output register is at 0x40000188.  Require pin-derived shifting
            // as well as those hardware addresses so an SDK helper alone is
            // not mistaken for an application assignment.
            Dictionary<int, int> constants = new Dictionary<int, int> { [0] = 0 };
            bool outputAddressConstructed = false;
            bool inputBaseConstructed = false;
            bool sawLoad = false;
            bool sawStore = false;
            bool inputOffsetLoad = false;
            bool pinShift = false;

            int limit = Math.Min(endIndex, startIndex + 80);
            for (int index = startIndex; index < limit; index++)
            {
                RvInstruction instruction = instructions[index];
                if (instruction.Kind == "load")
                {
                    sawLoad = true;
                    inputOffsetLoad |= instruction.Imm == 0x180;
                }
                else if (instruction.Kind == "store")
                {
                    sawStore = true;
                }

                if (instruction.Kind == "sll" && (instruction.Rs1 == 10 || instruction.Rs2 == 10))
                    pinShift = true;

                if ((instruction.Kind == "li" || instruction.Kind == "lui") &&
                    instruction.Rd.HasValue && instruction.Imm.HasValue)
                {
                    constants[instruction.Rd.Value] = instruction.Imm.Value;
                }
                else if (instruction.Kind == "addi" && instruction.Rd.HasValue &&
                    instruction.Rs1.HasValue && instruction.Imm.HasValue &&
                    constants.TryGetValue(instruction.Rs1.Value, out int addBase))
                {
                    constants[instruction.Rd.Value] = addBase + instruction.Imm.Value;
                }
                else if (instruction.Kind == "mv" && instruction.Rd.HasValue && instruction.Rs1.HasValue &&
                    constants.TryGetValue(instruction.Rs1.Value, out int moved))
                {
                    constants[instruction.Rd.Value] = moved;
                }
                else if (instruction.Rd.HasValue && instruction.Rd.Value != 0)
                {
                    constants.Remove(instruction.Rd.Value);
                }

                outputAddressConstructed |= constants.Values.Contains(0x40000188);
                inputBaseConstructed |= constants.Values.Contains(0x40000000);
                if (IsReturn(instruction))
                    break;
            }

            HashSet<string> kinds = new HashSet<string>(StringComparer.Ordinal);
            if (outputAddressConstructed && sawLoad && sawStore && pinShift)
                kinds.Add("write");
            if (inputBaseConstructed && inputOffsetLoad && sawLoad && !sawStore && pinShift)
                kinds.Add("read");
            return kinds;
        }

        private static GpioConfigPrimitiveProof ClassifyStackGpioConfig(
            Dictionary<int, int> pinOffsets,
            Dictionary<int, byte> stackBytes,
            HashSet<int> pointerOffsets)
        {
            foreach (KeyValuePair<int, int> pinOffset in pinOffsets)
            {
                int baseOffset = pinOffset.Key;
                if (!pointerOffsets.Contains(baseOffset) ||
                    !stackBytes.TryGetValue(baseOffset + 1, out byte function) ||
                    !stackBytes.TryGetValue(baseOffset + 2, out byte mode) || mode > 1 ||
                    !stackBytes.TryGetValue(baseOffset + 4, out byte drive) || drive != 0 ||
                    !stackBytes.TryGetValue(baseOffset + 5, out byte schmitt) || schmitt != 1)
                {
                    continue;
                }
                if (function == 11 && pinOffset.Value == 0)
                {
                    return new GpioConfigPrimitiveProof
                    {
                        Kind = mode == 0 ? "input-config" : "output-config",
                    };
                }
                if (function == 8 && mode == 1 && pinOffset.Value == 1)
                {
                    return new GpioConfigPrimitiveProof
                    {
                        Kind = "pwm-config",
                    };
                }
            }
            return null;
        }

        private static GpioConfigPrimitiveProof ClassifyGpioConfigPrimitive(
            List<RvInstruction> instructions,
            int startIndex,
            int endIndex)
        {
            // BL602's GLB_GPIO_Cfg_Type is a six-byte structure:
            // pin, function, mode, pull, drive, Schmitt.  The SDK's input/output
            // helpers build it on the stack with function=11 (SW GPIO),
            // mode=0/1, drive=0 and Schmitt=1 before calling GLB_GPIO_Init.
            Dictionary<int, int> constants = new Dictionary<int, int> { [0] = 0 };
            Dictionary<int, int> entryPinRegisters = new Dictionary<int, int>
            {
                [10] = 0,
                [11] = 1,
                [12] = 2,
            };
            // A cold error block may reuse a1 before the address-ordered
            // success block stores the original PWM pin argument.
            Dictionary<int, int> directEntryPinRegisters = new Dictionary<int, int>
            {
                [11] = 1,
            };
            Dictionary<int, byte> stackBytes = new Dictionary<int, byte>();
            Dictionary<int, int> pinOffsets = new Dictionary<int, int>();
            HashSet<int> pointerOffsets = new HashSet<int>();

            int limit = Math.Min(endIndex, startIndex + 96);
            for (int index = startIndex; index < limit; index++)
            {
                RvInstruction instruction = instructions[index];
                if (instruction.Kind == "store" && instruction.Rs1 == 2 &&
                    instruction.Rs2.HasValue && instruction.Imm.HasValue &&
                    instruction.StoreWidth.HasValue)
                {
                    int stackOffset = instruction.Imm.Value;
                    bool pinSource = entryPinRegisters.TryGetValue(
                        instruction.Rs2.Value, out int pinArgument);
                    if (!pinSource)
                    {
                        pinSource = directEntryPinRegisters.TryGetValue(
                            instruction.Rs2.Value, out pinArgument);
                    }
                    if (pinSource && instruction.StoreWidth.Value == 1)
                    {
                        pinOffsets[stackOffset] = pinArgument;
                    }
                    else if (constants.TryGetValue(instruction.Rs2.Value, out int stored))
                    {
                        for (int byteIndex = 0; byteIndex < instruction.StoreWidth.Value; byteIndex++)
                        {
                            stackBytes[stackOffset + byteIndex] =
                                (byte)((uint)stored >> (byteIndex * 8));
                        }
                    }
                }

                if (instruction.Call)
                {
                    GpioConfigPrimitiveProof proof =
                        ClassifyStackGpioConfig(pinOffsets, stackBytes, pointerOffsets);
                    if (proof != null)
                        return proof;
                }

                Dictionary<int, int> nextPinRegisters = new Dictionary<int, int>(entryPinRegisters);
                if (instruction.Rd.HasValue && instruction.Rd.Value != 0)
                    nextPinRegisters.Remove(instruction.Rd.Value);

                if ((instruction.Kind == "li" || instruction.Kind == "lui") &&
                    instruction.Rd.HasValue && instruction.Imm.HasValue)
                {
                    constants[instruction.Rd.Value] = instruction.Imm.Value;
                }
                else if (instruction.Kind == "addi" && instruction.Rd.HasValue &&
                    instruction.Rs1.HasValue && instruction.Imm.HasValue)
                {
                    if (constants.TryGetValue(instruction.Rs1.Value, out int addBase))
                        constants[instruction.Rd.Value] = addBase + instruction.Imm.Value;
                    else
                        constants.Remove(instruction.Rd.Value);

                    if (entryPinRegisters.TryGetValue(instruction.Rs1.Value, out int sourceArgument) &&
                        instruction.Imm.Value == 0)
                    {
                        nextPinRegisters[instruction.Rd.Value] = sourceArgument;
                    }
                    if (instruction.Rd.Value == 10 && instruction.Rs1.Value == 2)
                        pointerOffsets.Add(instruction.Imm.Value);
                }
                else if (instruction.Kind == "mv" && instruction.Rd.HasValue && instruction.Rs1.HasValue)
                {
                    if (constants.TryGetValue(instruction.Rs1.Value, out int moved))
                        constants[instruction.Rd.Value] = moved;
                    else
                        constants.Remove(instruction.Rd.Value);
                    if (entryPinRegisters.TryGetValue(instruction.Rs1.Value, out int sourceArgument))
                        nextPinRegisters[instruction.Rd.Value] = sourceArgument;
                    if (instruction.Rd.Value == 10 && instruction.Rs1.Value == 2)
                        pointerOffsets.Add(0);
                }
                else if (instruction.Rd.HasValue && instruction.Rd.Value != 0)
                {
                    constants.Remove(instruction.Rd.Value);
                }
                entryPinRegisters = nextPinRegisters;
                // Optimized RV32 functions may place a valid branch target
                // after an earlier error-path return.  The function boundary
                // and instruction limit already bound this scan.
            }
            return null;
        }

        private static bool BlockReachesConfigPrimitive(
            List<RvInstruction> instructions,
            Dictionary<int, int> instructionIndices,
            int startOffset,
            HashSet<int> primitives)
        {
            Queue<Tuple<int, int>> pending = new Queue<Tuple<int, int>>();
            HashSet<int> visited = new HashSet<int>();
            pending.Enqueue(Tuple.Create(startOffset, 0));
            while (pending.Count != 0)
            {
                Tuple<int, int> item = pending.Dequeue();
                if (item.Item2 > 24 || !instructionIndices.TryGetValue(item.Item1, out int index))
                    continue;
                int steps = item.Item2;
                while (index < instructions.Count && steps++ <= 24)
                {
                    RvInstruction instruction = instructions[index];
                    if (!visited.Add(instruction.Offset))
                        break;
                    if (instruction.Target.HasValue && primitives.Contains(instruction.Target.Value))
                        return true;
                    if (instruction.Kind == "branch" && instruction.Target.HasValue)
                    {
                        pending.Enqueue(Tuple.Create(instruction.Target.Value, steps));
                    }
                    else if (instruction.Kind == "j")
                    {
                        if (instruction.Target.HasValue)
                            pending.Enqueue(Tuple.Create(instruction.Target.Value, steps));
                        break;
                    }
                    else if (instruction.Kind == "jr" || IsReturn(instruction))
                    {
                        break;
                    }
                    index++;
                }
            }
            return false;
        }

        private static Dictionary<uint, int> FindGpioConfigTables(
            byte[] data,
            int firmwareStart,
            int firmwareEnd,
            List<RvInstruction> instructions,
            Dictionary<int, int> instructionIndices,
            HashSet<int> inputPrimitives,
            HashSet<int> outputPrimitives)
        {
            Dictionary<uint, int> tables = new Dictionary<uint, int>();
            if (inputPrimitives.Count == 0 || outputPrimitives.Count == 0)
                return tables;

            for (int offset = (firmwareStart + 3) & ~3; offset + 24 <= firmwareEnd; offset += 4)
            {
                int[] targets = new int[6];
                bool valid = true;
                for (int entry = 0; entry < targets.Length; entry++)
                {
                    uint runtimeAddress = ReadLe32(data, offset + entry * 4) & ~1u;
                    long relative = runtimeAddress - 0x23000000L;
                    long fileOffset = firmwareStart + relative;
                    if (relative < 0 || fileOffset < firmwareStart || fileOffset >= firmwareEnd)
                    {
                        valid = false;
                        break;
                    }
                    targets[entry] = (int)fileOffset;
                }
                if (!valid)
                    continue;

                bool directionsMatch = true;
                for (int entry = 0; entry < targets.Length; entry++)
                {
                    bool reachesInput = BlockReachesConfigPrimitive(
                        instructions, instructionIndices, targets[entry], inputPrimitives);
                    bool reachesOutput = BlockReachesConfigPrimitive(
                        instructions, instructionIndices, targets[entry], outputPrimitives);
                    bool expectedInput = entry < 3;
                    if (reachesInput == reachesOutput || reachesInput != expectedInput)
                    {
                        directionsMatch = false;
                        break;
                    }
                }
                if (directionsMatch)
                {
                    uint runtimeTable = 0x23000000u + (uint)(offset - firmwareStart);
                    tables[runtimeTable] = offset;
                }
            }
            return tables;
        }

        private static HashSet<int> FindGpioConfigDispatchers(
            List<RvInstruction> instructions,
            List<int> entries,
            Dictionary<int, int> instructionIndices,
            ICollection<uint> runtimeTables)
        {
            HashSet<int> dispatchers = new HashSet<int>();
            HashSet<int> tableAddresses = new HashSet<int>(runtimeTables.Select(item => unchecked((int)item)));
            for (int entryPosition = 0; entryPosition < entries.Count; entryPosition++)
            {
                int entry = entries[entryPosition];
                if (!instructionIndices.TryGetValue(entry, out int startIndex))
                    continue;
                int nextEntry = entryPosition + 1 < entries.Count
                    ? entries[entryPosition + 1]
                    : instructions[instructions.Count - 1].Offset + instructions[instructions.Count - 1].Size;
                Dictionary<int, int> constants = new Dictionary<int, int> { [0] = 0 };
                bool sawTableAddress = false;
                bool sawIndirectJump = false;
                for (int index = startIndex;
                    index < instructions.Count && instructions[index].Offset < nextEntry && index < startIndex + 80;
                    index++)
                {
                    RvInstruction instruction = instructions[index];
                    if ((instruction.Kind == "li" || instruction.Kind == "lui") &&
                        instruction.Rd.HasValue && instruction.Imm.HasValue)
                    {
                        constants[instruction.Rd.Value] = instruction.Imm.Value;
                    }
                    else if (instruction.Kind == "addi" && instruction.Rd.HasValue &&
                        instruction.Rs1.HasValue && instruction.Imm.HasValue &&
                        constants.TryGetValue(instruction.Rs1.Value, out int addBase))
                    {
                        constants[instruction.Rd.Value] = addBase + instruction.Imm.Value;
                    }
                    else if (instruction.Kind == "mv" && instruction.Rd.HasValue && instruction.Rs1.HasValue &&
                        constants.TryGetValue(instruction.Rs1.Value, out int moved))
                    {
                        constants[instruction.Rd.Value] = moved;
                    }
                    else if (instruction.Rd.HasValue && instruction.Rd.Value != 0)
                    {
                        constants.Remove(instruction.Rd.Value);
                    }

                    sawTableAddress |= constants.Values.Any(tableAddresses.Contains);
                    sawIndirectJump |= instruction.Kind == "jr" && instruction.Rs1 != 1;
                }
                if (sawTableAddress && sawIndirectJump)
                    dispatchers.Add(entry);
            }
            return dispatchers;
        }

        private const long SymbolicTokenLimit = -0x10000000000L;

        private static long MakeSymbolicToken(int offset, int register)
        {
            return long.MinValue / 2 + ((long)offset << 5) + register;
        }

        private static bool IsConcreteSymbol(long? value)
        {
            return value.HasValue && value.Value > SymbolicTokenLimit;
        }

        private static bool? EvaluateBranch(string branchKind, long? left, long? right)
        {
            if (!left.HasValue || !right.HasValue)
                return null;
            if (!IsConcreteSymbol(left) || !IsConcreteSymbol(right))
            {
                if (left.Value != right.Value)
                    return null;
                return branchKind == "eq" || branchKind == "ge" || branchKind == "geu";
            }

            long lhs = left.Value;
            long rhs = right.Value;
            if (branchKind == "eq") return lhs == rhs;
            if (branchKind == "ne") return lhs != rhs;
            if (branchKind == "lt") return lhs < rhs;
            if (branchKind == "ge") return lhs >= rhs;
            if (branchKind == "ltu") return (ulong)(uint)lhs < (ulong)(uint)rhs;
            if (branchKind == "geu") return (ulong)(uint)lhs >= (ulong)(uint)rhs;
            return null;
        }

        private static void ApplyCallClobber(ConfigTraceState state, int callOffset)
        {
            foreach (int register in new[] { 1, 5, 6, 7, 10, 11, 12, 13, 14, 15, 16, 17 })
                state.Registers[register] = null;
            state.Registers[10] = MakeSymbolicToken(callOffset, 10);
            state.Registers[0] = 0;
        }

        private static HashSet<int> TraceConfigModes(
            List<RvInstruction> instructions,
            Dictionary<int, int> instructionIndices,
            int startIndex,
            int endOffset,
            int dispatcher,
            int directionArgument,
            int pullArgument)
        {
            HashSet<int> modes = new HashSet<int>();
            ConfigTraceState initial = new ConfigTraceState { InstructionIndex = startIndex };
            initial.Registers[0] = 0;
            initial.Registers[10] = MakeSymbolicToken(instructions[startIndex].Offset, 10);
            initial.Registers[11] = directionArgument;
            initial.Registers[12] = pullArgument;
            Queue<ConfigTraceState> pending = new Queue<ConfigTraceState>();
            HashSet<string> visited = new HashSet<string>(StringComparer.Ordinal);
            pending.Enqueue(initial);

            while (pending.Count != 0 && visited.Count < 512)
            {
                ConfigTraceState state = pending.Dequeue();
                while (state.InstructionIndex < instructions.Count && state.Steps++ < 400)
                {
                    RvInstruction instruction = instructions[state.InstructionIndex];
                    if (instruction.Offset >= endOffset)
                        break;
                    string stateKey = instruction.Offset.ToString(CultureInfo.InvariantCulture) + "|" +
                        string.Join(",", state.Registers.Select(value => value.HasValue
                            ? value.Value.ToString(CultureInfo.InvariantCulture)
                            : "?")) + "|" +
                        string.Join(",", state.ObjectModes.OrderBy(item => item.Key)
                            .Select(item => item.Key.ToString(CultureInfo.InvariantCulture) + "=" +
                                item.Value.ToString(CultureInfo.InvariantCulture)));
                    if (!visited.Add(stateKey))
                        break;

                    if (instruction.Kind == "branch" && instruction.Target.HasValue)
                    {
                        long? left = instruction.Rs1.HasValue ? state.Registers[instruction.Rs1.Value] : null;
                        long? right = instruction.Rs2.HasValue ? state.Registers[instruction.Rs2.Value] : null;
                        bool? taken = EvaluateBranch(instruction.BranchKind, left, right);
                        if (taken != false && instructionIndices.TryGetValue(
                            instruction.Target.Value, out int targetIndex))
                        {
                            ConfigTraceState branchState = state.Clone();
                            branchState.InstructionIndex = targetIndex;
                            pending.Enqueue(branchState);
                        }
                        if (taken == true)
                            break;
                        state.InstructionIndex++;
                        continue;
                    }

                    if (instruction.Kind == "j")
                    {
                        if (instruction.Target.HasValue &&
                            instructionIndices.TryGetValue(instruction.Target.Value, out int targetIndex))
                        {
                            state.InstructionIndex = targetIndex;
                            continue;
                        }
                        break;
                    }

                    if (instruction.Call)
                    {
                        if (instruction.Target == dispatcher)
                        {
                            long? device = state.Registers[10];
                            if (device.HasValue && state.ObjectModes.TryGetValue(device.Value, out int mode))
                                modes.Add(mode);
                            break;
                        }
                        ApplyCallClobber(state, instruction.Offset);
                        state.InstructionIndex++;
                        continue;
                    }
                    if (instruction.Kind == "jr" || IsReturn(instruction))
                        break;

                    if (instruction.Kind == "store" && instruction.StoreWidth == 4 &&
                        instruction.Imm == 4 && instruction.Rs1.HasValue && instruction.Rs2.HasValue)
                    {
                        long? device = state.Registers[instruction.Rs1.Value];
                        long? stored = state.Registers[instruction.Rs2.Value];
                        if (device.HasValue && IsConcreteSymbol(stored) && stored.Value >= 1 && stored.Value <= 6)
                            state.ObjectModes[device.Value] = (int)stored.Value;
                    }

                    if (instruction.Kind == "load" && instruction.Rd.HasValue)
                    {
                        state.Registers[instruction.Rd.Value] =
                            MakeSymbolicToken(instruction.Offset, instruction.Rd.Value);
                    }
                    else if ((instruction.Kind == "li" || instruction.Kind == "lui") &&
                        instruction.Rd.HasValue && instruction.Imm.HasValue)
                    {
                        state.Registers[instruction.Rd.Value] = instruction.Imm.Value;
                    }
                    else if (instruction.Kind == "mv" && instruction.Rd.HasValue && instruction.Rs1.HasValue)
                    {
                        state.Registers[instruction.Rd.Value] = state.Registers[instruction.Rs1.Value];
                    }
                    else if (instruction.Kind == "addi" && instruction.Rd.HasValue &&
                        instruction.Rs1.HasValue && instruction.Imm.HasValue)
                    {
                        long? source = state.Registers[instruction.Rs1.Value];
                        state.Registers[instruction.Rd.Value] = IsConcreteSymbol(source)
                            ? source.Value + instruction.Imm.Value
                            : instruction.Imm.Value == 0 ? source : null;
                    }
                    else if (instruction.Kind == "andi" && instruction.Rd.HasValue &&
                        instruction.Rs1.HasValue && instruction.Imm.HasValue)
                    {
                        long? source = state.Registers[instruction.Rs1.Value];
                        state.Registers[instruction.Rd.Value] = IsConcreteSymbol(source)
                            ? (long?)(source.Value & instruction.Imm.Value)
                            : (long?)null;
                    }
                    else if (instruction.Kind == "slli" && instruction.Rd.HasValue &&
                        instruction.Rs1.HasValue && instruction.Imm.HasValue)
                    {
                        long? source = state.Registers[instruction.Rs1.Value];
                        state.Registers[instruction.Rd.Value] = IsConcreteSymbol(source)
                            ? (long?)(source.Value << instruction.Imm.Value)
                            : (long?)null;
                    }
                    else if (instruction.Kind == "add" && instruction.Rd.HasValue &&
                        instruction.Rs1.HasValue && instruction.Rs2.HasValue)
                    {
                        long? left = state.Registers[instruction.Rs1.Value];
                        long? right = state.Registers[instruction.Rs2.Value];
                        state.Registers[instruction.Rd.Value] =
                            IsConcreteSymbol(left) && IsConcreteSymbol(right)
                                ? (long?)(left.Value + right.Value)
                                : (long?)null;
                    }
                    else if (instruction.Rd.HasValue && instruction.Rd.Value != 0)
                    {
                        state.Registers[instruction.Rd.Value] = null;
                    }
                    state.Registers[0] = 0;
                    state.InstructionIndex++;
                }
            }
            return modes;
        }

        private static HashSet<string> TraceDirectConfigDirections(
            List<RvInstruction> instructions,
            Dictionary<int, int> instructionIndices,
            int startIndex,
            int endOffset,
            HashSet<int> inputPrimitives,
            HashSet<int> outputPrimitives,
            int directionArgument,
            int pullArgument)
        {
            HashSet<string> directions = new HashSet<string>(StringComparer.Ordinal);
            long entryPin = MakeSymbolicToken(instructions[startIndex].Offset, 10);
            ConfigTraceState initial = new ConfigTraceState { InstructionIndex = startIndex };
            initial.Registers[0] = 0;
            initial.Registers[10] = entryPin;
            initial.Registers[11] = directionArgument;
            initial.Registers[12] = pullArgument;
            Queue<ConfigTraceState> pending = new Queue<ConfigTraceState>();
            HashSet<string> visited = new HashSet<string>(StringComparer.Ordinal);
            pending.Enqueue(initial);

            while (pending.Count != 0 && visited.Count < 256)
            {
                ConfigTraceState state = pending.Dequeue();
                while (state.InstructionIndex < instructions.Count && state.Steps++ < 160)
                {
                    RvInstruction instruction = instructions[state.InstructionIndex];
                    if (instruction.Offset >= endOffset)
                        break;
                    string stateKey = instruction.Offset.ToString(CultureInfo.InvariantCulture) + "|" +
                        string.Join(",", state.Registers.Select(value => value.HasValue
                            ? value.Value.ToString(CultureInfo.InvariantCulture)
                            : "?"));
                    if (!visited.Add(stateKey))
                        break;

                    if (instruction.Target.HasValue && state.Registers[10] == entryPin)
                    {
                        if (inputPrimitives.Contains(instruction.Target.Value))
                        {
                            directions.Add("input");
                            break;
                        }
                        if (outputPrimitives.Contains(instruction.Target.Value))
                        {
                            directions.Add("output");
                            break;
                        }
                    }

                    if (instruction.Kind == "branch" && instruction.Target.HasValue)
                    {
                        long? left = instruction.Rs1.HasValue ? state.Registers[instruction.Rs1.Value] : null;
                        long? right = instruction.Rs2.HasValue ? state.Registers[instruction.Rs2.Value] : null;
                        bool? taken = EvaluateBranch(instruction.BranchKind, left, right);
                        if (taken != false && instructionIndices.TryGetValue(
                            instruction.Target.Value, out int targetIndex))
                        {
                            ConfigTraceState branchState = state.Clone();
                            branchState.InstructionIndex = targetIndex;
                            pending.Enqueue(branchState);
                        }
                        if (taken == true)
                            break;
                        state.InstructionIndex++;
                        continue;
                    }
                    if (instruction.Kind == "j")
                    {
                        if (instruction.Target.HasValue &&
                            instructionIndices.TryGetValue(instruction.Target.Value, out int targetIndex))
                        {
                            state.InstructionIndex = targetIndex;
                            continue;
                        }
                        break;
                    }
                    if (instruction.Call)
                    {
                        ApplyCallClobber(state, instruction.Offset);
                        state.InstructionIndex++;
                        continue;
                    }
                    if (instruction.Kind == "jr" || IsReturn(instruction))
                        break;

                    if (instruction.Kind == "load" && instruction.Rd.HasValue)
                    {
                        state.Registers[instruction.Rd.Value] =
                            MakeSymbolicToken(instruction.Offset, instruction.Rd.Value);
                    }
                    else if ((instruction.Kind == "li" || instruction.Kind == "lui") &&
                        instruction.Rd.HasValue && instruction.Imm.HasValue)
                    {
                        state.Registers[instruction.Rd.Value] = instruction.Imm.Value;
                    }
                    else if (instruction.Kind == "mv" && instruction.Rd.HasValue && instruction.Rs1.HasValue)
                    {
                        state.Registers[instruction.Rd.Value] = state.Registers[instruction.Rs1.Value];
                    }
                    else if (instruction.Kind == "addi" && instruction.Rd.HasValue &&
                        instruction.Rs1.HasValue && instruction.Imm.HasValue)
                    {
                        long? source = state.Registers[instruction.Rs1.Value];
                        state.Registers[instruction.Rd.Value] = IsConcreteSymbol(source)
                            ? source.Value + instruction.Imm.Value
                            : instruction.Imm.Value == 0 ? source : null;
                    }
                    else if (instruction.Kind == "andi" && instruction.Rd.HasValue &&
                        instruction.Rs1.HasValue && instruction.Imm.HasValue)
                    {
                        long? source = state.Registers[instruction.Rs1.Value];
                        state.Registers[instruction.Rd.Value] = IsConcreteSymbol(source)
                            ? (long?)(source.Value & instruction.Imm.Value)
                            : (long?)null;
                    }
                    else if (instruction.Kind == "slli" && instruction.Rd.HasValue &&
                        instruction.Rs1.HasValue && instruction.Imm.HasValue)
                    {
                        long? source = state.Registers[instruction.Rs1.Value];
                        state.Registers[instruction.Rd.Value] = IsConcreteSymbol(source)
                            ? (long?)(source.Value << instruction.Imm.Value)
                            : (long?)null;
                    }
                    else if (instruction.Kind == "add" && instruction.Rd.HasValue &&
                        instruction.Rs1.HasValue && instruction.Rs2.HasValue)
                    {
                        long? left = state.Registers[instruction.Rs1.Value];
                        long? right = state.Registers[instruction.Rs2.Value];
                        state.Registers[instruction.Rd.Value] =
                            IsConcreteSymbol(left) && IsConcreteSymbol(right)
                                ? (long?)(left.Value + right.Value)
                                : (long?)null;
                    }
                    else if (instruction.Rd.HasValue && instruction.Rd.Value != 0)
                    {
                        state.Registers[instruction.Rd.Value] = null;
                    }
                    state.Registers[0] = 0;
                    state.InstructionIndex++;
                }
            }
            return directions;
        }

        private static Dictionary<int, ConfigApiProof> FindGpioConfigApis(
            List<RvInstruction> instructions,
            List<CallRecord> transfers,
            List<int> entries,
            Dictionary<int, int> instructionIndices,
            HashSet<int> dispatchers,
            HashSet<int> inputPrimitives,
            HashSet<int> outputPrimitives)
        {
            Dictionary<int, ConfigApiProof> apis = new Dictionary<int, ConfigApiProof>();
            foreach (int dispatcher in dispatchers)
            {
                foreach (int caller in transfers.Where(item => item.Target == dispatcher)
                    .Select(item => FunctionEntryForOffset(entries, item.Offset))
                    .Where(item => item >= 0)
                    .Distinct())
                {
                    int entryPosition = entries.BinarySearch(caller);
                    if (entryPosition < 0 || !instructionIndices.TryGetValue(caller, out int startIndex))
                        continue;
                    int endOffset = entryPosition + 1 < entries.Count
                        ? entries[entryPosition + 1]
                        : instructions[instructions.Count - 1].Offset + instructions[instructions.Count - 1].Size;
                    Dictionary<int, HashSet<int>> modesByDirection = new Dictionary<int, HashSet<int>>
                    {
                        [0] = new HashSet<int>(),
                        [1] = new HashSet<int>(),
                    };
                    for (int direction = 0; direction <= 1; direction++)
                    {
                        for (int pull = 0; pull <= 3; pull++)
                        {
                            modesByDirection[direction].UnionWith(TraceConfigModes(
                                instructions, instructionIndices, startIndex, endOffset,
                                dispatcher, direction, pull));
                        }
                    }
                    if (modesByDirection[0].Count != 0 && modesByDirection[1].Count != 0 &&
                        modesByDirection[0].All(mode => mode >= 1 && mode <= 3) &&
                        modesByDirection[1].All(mode => mode >= 4 && mode <= 6))
                    {
                        apis[caller] = new ConfigApiProof
                        {
                            Directions = new Dictionary<int, string>
                            {
                                [0] = "input",
                                [1] = "output",
                            },
                            Method = "six-mode HOSAL dispatch table",
                        };
                    }
                }
            }

            HashSet<int> directWrapperCallers = transfers.Where(item =>
                inputPrimitives.Contains(item.Target) || outputPrimitives.Contains(item.Target))
                .Select(item => FunctionEntryForOffset(entries, item.Offset))
                .Where(item => item >= 0)
                .ToHashSet();
            foreach (int caller in directWrapperCallers)
            {
                int entryPosition = entries.BinarySearch(caller);
                if (entryPosition < 0 || !instructionIndices.TryGetValue(caller, out int startIndex))
                    continue;
                int endOffset = entryPosition + 1 < entries.Count
                    ? entries[entryPosition + 1]
                    : instructions[instructions.Count - 1].Offset + instructions[instructions.Count - 1].Size;
                if (endOffset - caller > 0x100)
                    continue;

                Dictionary<int, string> mapping = new Dictionary<int, string>();
                for (int directionArgument = 0; directionArgument <= 1; directionArgument++)
                {
                    HashSet<string> directions = new HashSet<string>(StringComparer.Ordinal);
                    for (int pull = 0; pull <= 3; pull++)
                    {
                        directions.UnionWith(TraceDirectConfigDirections(
                            instructions,
                            instructionIndices,
                            startIndex,
                            endOffset,
                            inputPrimitives,
                            outputPrimitives,
                            directionArgument,
                            pull));
                    }
                    if (directions.Count == 1)
                        mapping[directionArgument] = directions.First();
                }
                if (mapping.Count == 2)
                {
                    apis[caller] = new ConfigApiProof
                    {
                        Directions = mapping,
                        Method = "direction-selecting wrapper",
                    };
                }
            }
            return apis;
        }

        private static void AddHardwareGpioFindings(
            byte[] data,
            int firmwareStart,
            int firmwareEnd,
            List<RvInstruction> instructions,
            List<CallRecord> transfers,
            AnalysisResult result)
        {
            if (instructions.Count == 0 || transfers.Count == 0)
                return;

            List<int> entries = transfers.Select(item => item.Target)
                .Append(instructions[0].Offset)
                .Distinct()
                .OrderBy(item => item)
                .ToList();
            Dictionary<int, int> instructionIndices = instructions
                .Select((instruction, index) => new { instruction.Offset, Index = index })
                .GroupBy(item => item.Offset)
                .ToDictionary(group => group.Key, group => group.First().Index);
            Dictionary<int, List<CallRecord>> transfersByCaller = transfers
                .GroupBy(item => FunctionEntryForOffset(entries, item.Offset))
                .ToDictionary(group => group.Key, group => group.ToList());
            Dictionary<string, HashSet<int>> primitives = new Dictionary<string, HashSet<int>>(StringComparer.Ordinal)
            {
                ["read"] = new HashSet<int>(),
                ["write"] = new HashSet<int>(),
                ["input-config"] = new HashSet<int>(),
                ["output-config"] = new HashSet<int>(),
                ["pwm-config"] = new HashSet<int>(),
            };

            for (int entryPosition = 0; entryPosition < entries.Count; entryPosition++)
            {
                int entry = entries[entryPosition];
                if (!instructionIndices.TryGetValue(entry, out int startIndex))
                    continue;
                int nextEntry = entryPosition + 1 < entries.Count
                    ? entries[entryPosition + 1]
                    : instructions[instructions.Count - 1].Offset + instructions[instructions.Count - 1].Size;
                int endIndex = startIndex;
                while (endIndex < instructions.Count && instructions[endIndex].Offset < nextEntry)
                    endIndex++;
                foreach (string kind in ClassifyGpioPrimitive(instructions, startIndex, endIndex))
                    primitives[kind].Add(entry);
                GpioConfigPrimitiveProof configProof =
                    ClassifyGpioConfigPrimitive(instructions, startIndex, endIndex);
                if (configProof != null)
                    primitives[configProof.Kind].Add(entry);
            }

            Dictionary<uint, int> configTables = FindGpioConfigTables(
                data,
                firmwareStart,
                firmwareEnd,
                instructions,
                instructionIndices,
                primitives["input-config"],
                primitives["output-config"]);
            HashSet<int> configDispatchers = FindGpioConfigDispatchers(
                instructions, entries, instructionIndices, configTables.Keys);
            Dictionary<int, ConfigApiProof> configApis = FindGpioConfigApis(
                instructions,
                transfers,
                entries,
                instructionIndices,
                configDispatchers,
                primitives["input-config"],
                primitives["output-config"]);
            ExtractSwitchTable(data, firmwareStart, firmwareEnd, transfers, configApis, instructions, result);
            bool reportedConfig = false;
            foreach (string direction in new[] { "input", "output" })
            {
                string primitiveKind = direction + "-config";
                List<CallRecord> directConfigCalls = transfers.Where(item =>
                    primitives[primitiveKind].Contains(item.Target) &&
                    item.Args[0].HasValue && item.Args[0].Value >= 0 && item.Args[0].Value <= 31)
                    .OrderBy(item => item.Offset)
                    .ToList();
                HashSet<int> suppressedDirectOffsets = new HashSet<int>();
                foreach (IGrouping<int, CallRecord> primitiveCalls in directConfigCalls.GroupBy(
                    item => item.Target))
                {
                    suppressedDirectOffsets.UnionWith(FindGpioSweepOffsets(
                        primitiveCalls.ToList(), direction + " configuration", result));
                }
                foreach (IGrouping<string, CallRecord> group in directConfigCalls
                    .Where(item => !suppressedDirectOffsets.Contains(item.Offset))
                    .GroupBy(item =>
                        item.Args[0].Value.ToString(CultureInfo.InvariantCulture) + ":" +
                        item.Target.ToString(CultureInfo.InvariantCulture), StringComparer.Ordinal))
                {
                    List<CallRecord> calls = group.OrderBy(item => item.Offset).ToList();
                    int pin = calls[0].Args[0].Value;
                    int primitive = calls[0].Target;
                    string sites = string.Join(", ", calls.Take(4)
                        .Select(item => "0x" + item.Offset.ToString("X", CultureInfo.InvariantCulture)));
                    if (calls.Count > 4)
                        sites += ", +" + (calls.Count - 4).ToString(CultureInfo.InvariantCulture) + " more";
                    AddFinding(result,
                        pin,
                        "GPIO " + direction + " configuration (role unresolved)",
                        Confidence.High,
                        "Hardware-proven BL602 configuration",
                        "constant GPIO" + pin.ToString(CultureInfo.InvariantCulture) +
                            " directly reaches stack-built GLB_GPIO_Cfg_Type helper 0x" +
                            primitive.ToString("X", CultureInfo.InvariantCulture) + " at " + sites,
                        false, direction == "output" ? Proof.OutputConfig : Proof.InputConfig);
                    reportedConfig = true;
                }
            }

            List<CallRecord> configCalls = transfers.Where(item =>
                configApis.ContainsKey(item.Target) &&
                item.Args[0].HasValue && item.Args[0].Value >= 0 && item.Args[0].Value <= 31 &&
                item.Args[1].HasValue && (item.Args[1].Value == 0 || item.Args[1].Value == 1))
                .OrderBy(item => item.Offset)
                .ToList();
            HashSet<int> suppressedConfigOffsets = new HashSet<int>();
            foreach (IGrouping<string, CallRecord> apiDirectionCalls in configCalls.GroupBy(item =>
                item.Target.ToString(CultureInfo.InvariantCulture) + ":" +
                item.Args[1].Value.ToString(CultureInfo.InvariantCulture), StringComparer.Ordinal))
            {
                string direction = configApis[apiDirectionCalls.First().Target].Directions[
                    apiDirectionCalls.First().Args[1].Value];
                suppressedConfigOffsets.UnionWith(FindGpioSweepOffsets(
                    apiDirectionCalls.ToList(), direction + " configuration", result));
            }

            foreach (IGrouping<string, CallRecord> group in configCalls
                .Where(item => !suppressedConfigOffsets.Contains(item.Offset))
                .GroupBy(item =>
                    item.Args[0].Value.ToString(CultureInfo.InvariantCulture) + ":" +
                    item.Args[1].Value.ToString(CultureInfo.InvariantCulture) + ":" +
                    item.Target.ToString(CultureInfo.InvariantCulture), StringComparer.Ordinal))
            {
                List<CallRecord> calls = group.OrderBy(item => item.Offset).ToList();
                int pin = calls[0].Args[0].Value;
                int api = calls[0].Target;
                ConfigApiProof proof = configApis[api];
                string direction = proof.Directions[calls[0].Args[1].Value];
                string sites = string.Join(", ", calls.Take(4)
                    .Select(item => "0x" + item.Offset.ToString("X", CultureInfo.InvariantCulture)));
                if (calls.Count > 4)
                    sites += ", +" + (calls.Count - 4).ToString(CultureInfo.InvariantCulture) + " more";
                AddFinding(result,
                    pin,
                    "GPIO " + direction + " configuration (role unresolved)",
                    Confidence.High,
                    "Hardware-proven BL602 configuration",
                        "constant GPIO" + pin.ToString(CultureInfo.InvariantCulture) +
                            " reaches config API 0x" + api.ToString("X", CultureInfo.InvariantCulture) +
                            " at " + sites +
                            "; its direction is proven by a " + proof.Method +
                            " leading to a stack-built GLB_GPIO_Cfg_Type helper",
                    false, direction == "output" ? Proof.OutputConfig : Proof.InputConfig);
                reportedConfig = true;
            }
            if (reportedConfig)
            {
                const string configNote = "Hardware-proven GPIO configuration rows establish configured direction only; they do not identify the attached device role or electrical polarity.";
                if (!result.Notes.Contains(configNote))
                    result.Notes.Add(configNote);
            }
            else if (configTables.Count != 0)
            {
                AddDiagnostic(result, "Hardware-proven BL602 GPIO input/output configuration helpers and six-mode HOSAL dispatch table found, but no constant application pin reaches a proven configuration API.");
            }

            HashSet<int> pwmTargets = new HashSet<int>(primitives["pwm-config"]);
            Dictionary<int, int> pwmDepth = primitives["pwm-config"]
                .ToDictionary(item => item, item => 0);
            Dictionary<int, int> pwmPrimitive = primitives["pwm-config"]
                .ToDictionary(item => item, item => item);
            const int maxPwmWrapperDepth = 1;
            for (int wrapperDepth = 1; wrapperDepth <= maxPwmWrapperDepth; wrapperDepth++)
            {
                foreach (int caller in entries)
                {
                    if (pwmTargets.Contains(caller))
                        continue;
                    int entryPosition = entries.BinarySearch(caller);
                    int nextEntry = entryPosition + 1 < entries.Count
                        ? entries[entryPosition + 1]
                        : instructions[instructions.Count - 1].Offset + instructions[instructions.Count - 1].Size;
                    if (nextEntry - caller > 0x100)
                        continue;
                    if (!transfersByCaller.TryGetValue(caller, out List<CallRecord> callerTransfers))
                        continue;
                    List<CallRecord> pwmTransfers = callerTransfers.Where(item =>
                        pwmDepth.TryGetValue(item.Target, out int depth) &&
                        depth == wrapperDepth - 1).ToList();
                    if (pwmTransfers.Count == 0 || pwmTransfers.Any(item => item.Args[1].HasValue))
                        continue;
                    List<int> origins = pwmTransfers.Select(item => pwmPrimitive[item.Target])
                        .Distinct()
                        .ToList();
                    if (origins.Count != 1)
                        continue;
                    pwmTargets.Add(caller);
                    pwmDepth[caller] = wrapperDepth;
                    pwmPrimitive[caller] = origins[0];
                }
            }

            List<CallRecord> pwmCalls = transfers.Where(item =>
                pwmTargets.Contains(item.Target) &&
                !pwmTargets.Contains(FunctionEntryForOffset(entries, item.Offset)) &&
                item.Args[0].HasValue && item.Args[0].Value >= 0 && item.Args[0].Value <= 4 &&
                item.Args[1].HasValue && item.Args[1].Value >= 0 && item.Args[1].Value <= 22 &&
                item.Args[1].Value % 5 == item.Args[0].Value)
                .OrderBy(item => item.Offset)
                .ToList();
            foreach (IGrouping<string, CallRecord> group in pwmCalls.GroupBy(item =>
                item.Args[0].Value.ToString(CultureInfo.InvariantCulture) + ":" +
                item.Args[1].Value.ToString(CultureInfo.InvariantCulture) + ":" +
                pwmPrimitive[item.Target].ToString(CultureInfo.InvariantCulture),
                StringComparer.Ordinal))
            {
                List<CallRecord> calls = group.OrderBy(item => item.Offset).ToList();
                int channel = calls[0].Args[0].Value;
                int pin = calls[0].Args[1].Value;
                int primitive = pwmPrimitive[calls[0].Target];
                int depth = calls.Min(item => pwmDepth[item.Target]);
                string sites = string.Join(", ", calls.Take(4)
                    .Select(item => "0x" + item.Offset.ToString("X", CultureInfo.InvariantCulture)));
                if (calls.Count > 4)
                    sites += ", +" + (calls.Count - 4).ToString(CultureInfo.InvariantCulture) + " more";
                AddFinding(result,
                    pin,
                    "PWM output (channel " + channel.ToString(CultureInfo.InvariantCulture) + ")",
                    depth == 0 ? Confidence.High : Confidence.Medium,
                    "Hardware-proven BL602 PWM configuration",
                    "constant PWM channel " + channel.ToString(CultureInfo.InvariantCulture) +
                        " and GPIO" + pin.ToString(CultureInfo.InvariantCulture) +
                        " satisfy BL602 GPIO%5 channel routing and " +
                        "reach stack-built GLB_GPIO_Cfg_Type function 8 helper 0x" +
                        primitive.ToString("X", CultureInfo.InvariantCulture) +
                        " at " + sites,
                    false, Proof.Driver);
            }
            if (pwmCalls.Count != 0)
            {
                const string pwmNote = "Hardware-proven PWM rows establish channel and GPIO routing; electrical polarity and the attached colour/device role remain unresolved.";
                if (!result.Notes.Contains(pwmNote))
                    result.Notes.Add(pwmNote);
            }

            foreach (string kind in new[] { "read", "write" })
            {
                if (primitives[kind].Count == 0)
                    continue;

                HashSet<int> semanticTargets = new HashSet<int>(primitives[kind]);
                Dictionary<int, int> semanticDepth = primitives[kind].ToDictionary(item => item, item => 0);
                Dictionary<int, int> semanticPrimitive = primitives[kind].ToDictionary(item => item, item => item);
                // Cover the small HOSAL/device-registry wrappers used by the
                // SDK, but stop before treating arbitrary application call
                // graph ancestry as GPIO semantics.
                for (int wrapperDepth = 1; wrapperDepth <= 2; wrapperDepth++)
                {
                    foreach (int caller in entries)
                    {
                        if (semanticTargets.Contains(caller))
                            continue;
                        int entryPosition = entries.BinarySearch(caller);
                        int nextEntry = entryPosition + 1 < entries.Count
                            ? entries[entryPosition + 1]
                            : instructions[instructions.Count - 1].Offset + instructions[instructions.Count - 1].Size;
                        if (nextEntry - caller > 0x100)
                            continue;
                        if (!transfersByCaller.TryGetValue(caller, out List<CallRecord> callerTransfers))
                            continue;
                        List<CallRecord> semanticTransfers = callerTransfers.Where(item =>
                            semanticDepth.TryGetValue(item.Target, out int depth) &&
                            depth == wrapperDepth - 1).ToList();
                        if (semanticTransfers.Count == 0 || semanticTransfers.Any(item => item.Args[0].HasValue))
                            continue;
                        List<int> origins = semanticTransfers.Select(item => semanticPrimitive[item.Target])
                            .Distinct()
                            .ToList();
                        if (origins.Count != 1)
                            continue;
                        semanticTargets.Add(caller);
                        semanticDepth[caller] = wrapperDepth;
                        semanticPrimitive[caller] = origins[0];
                    }
                }

                List<CallRecord> pinCalls = transfers.Where(item =>
                    semanticTargets.Contains(item.Target) &&
                    !semanticTargets.Contains(FunctionEntryForOffset(entries, item.Offset)) &&
                    item.Args[0].HasValue && item.Args[0].Value >= 0 && item.Args[0].Value <= 31)
                    .OrderBy(item => item.Offset)
                    .ToList();
                HashSet<int> suppressedOffsets = new HashSet<int>();
                foreach (IGrouping<int, CallRecord> primitiveCalls in pinCalls.GroupBy(item =>
                    semanticPrimitive[item.Target]))
                {
                    suppressedOffsets.UnionWith(FindGpioSweepOffsets(
                        primitiveCalls.OrderBy(item => item.Offset).ToList(),
                        kind,
                        result));
                }
                List<CallRecord> reportableCalls = pinCalls
                    .Where(item => !suppressedOffsets.Contains(item.Offset))
                    .ToList();

                if (pinCalls.Count == 0)
                {
                    foreach (int primitive in primitives[kind].OrderBy(item => item))
                    {
                        AddDiagnostic(result, "Hardware GPIO " + kind + " primitive found at 0x" +
                            primitive.ToString("X", CultureInfo.InvariantCulture) +
                            ", but no constant application pin reaches it.");
                    }
                    continue;
                }

                foreach (IGrouping<string, CallRecord> group in reportableCalls.GroupBy(item =>
                    item.Args[0].Value.ToString(CultureInfo.InvariantCulture) + ":" +
                    semanticPrimitive[item.Target].ToString(CultureInfo.InvariantCulture),
                    StringComparer.Ordinal))
                {
                    List<CallRecord> calls = group.OrderBy(item => item.Offset).ToList();
                    int pin = calls[0].Args[0].Value;
                    int primitive = semanticPrimitive[calls[0].Target];
                    int depth = calls.Min(item => semanticDepth[item.Target]);
                    int stateSite = -1;
                    if (kind == "write")
                    {
                        foreach (CallRecord call in calls)
                        {
                            int p = call.Offset;
                            // sltu a1,zero,a0 normalises the requested state.
                            // A separate constant selects the pin, and s0 is
                            // saved to RAM after the write (possibly a pair).
                            if (p < firmwareStart + 10 || p + 24 > firmwareEnd ||
                                ReadLe32(data, p - 10) != 0x00a035b3 || ReadLe16(data, p - 6) != 0x842a ||
                                ReadLe16(data, p - 2) != 0xc606)
                                continue;
                            int save = p + 4;
                            if (ReadLe32(data, save) == 0x00143593)
                            {
                                RvInstruction other = DecodeRv32(ReadLe32(data, save + 6), save + 6);
                                if (!other.Call || other.Target != call.Target)
                                    continue;
                                save += 10;
                            }
                            if ((ReadLe32(data, save) & 0xfffc0fff) == 0x420007b7 &&
                                ReadLe16(data, save + 4) == 0x40b2 &&
                                (ReadLe32(data, save + 6) & 0x01fff07f) == 0x00878023)
                                stateSite = p;
                        }
                    }
                    string sites = string.Join(", ", calls.Take(4)
                        .Select(item => "0x" + item.Offset.ToString("X", CultureInfo.InvariantCulture)));
                    if (calls.Count > 4)
                        sites += ", +" + (calls.Count - 4).ToString(CultureInfo.InvariantCulture) + " more";
                    AddFinding(result,
                        pin,
                        "GPIO " + (kind == "write" ? "output" : "input") + " use (role unresolved)",
                        depth == 0 ? Confidence.High : Confidence.Medium,
                        "Hardware-proven RV32 data flow",
                        "GLB GPIO " + kind + " primitive 0x" +
                            primitive.ToString("X", CultureInfo.InvariantCulture) +
                            "; constant GPIO" + pin.ToString(CultureInfo.InvariantCulture) +
                            " reaches the semantic call chain at " + sites,
                        false, kind == "write" ? Proof.Write : Proof.Read, null, stateSite);
                }

                if (reportableCalls.Count != 0)
                {
                    const string note = "Hardware-proven application GPIO rows establish pin use and direction only; the attached device role remains unresolved unless separate evidence names it.";
                    if (!result.Notes.Contains(note))
                        result.Notes.Add(note);
                }
            }
        }

        private static HashSet<int> FindGpioSweepOffsets(
            List<CallRecord> calls,
            string kind,
            AnalysisResult result)
        {
            HashSet<int> suppressed = new HashSet<int>();
            List<CallRecord> cluster = new List<CallRecord>();
            Action inspectCluster = () =>
            {
                if (cluster.Count == 0)
                    return;
                List<int> pins = cluster.Select(item => item.Args[0].Value).Distinct().OrderBy(item => item).ToList();
                bool allBinary = cluster.All(item => item.Args[1] == 0 || item.Args[1] == 1);
                bool exercisesBothLevels = !kind.Contains("configuration") && pins.Count >= 5 && pins.All(pin =>
                    cluster.Any(item => item.Args[0] == pin && item.Args[1] == 0) &&
                    cluster.Any(item => item.Args[0] == pin && item.Args[1] == 1));
                // Broad GPIO walking/self-test sequences occur across eWeLink
                // families and describe SDK coverage, not fitted PCB roles.
                bool broadSingleLevelSetup = pins.Count >= 8 && allBinary;
                if (!exercisesBothLevels && !broadSingleLevelSetup)
                    return;
                foreach (CallRecord call in cluster)
                    suppressed.Add(call.Offset);
                AddDiagnostic(result, "Hardware-proven GPIO " + kind + " sweep/setup exercises GPIOs [" +
                    string.Join(",", pins) + "] in a dense sequence at 0x" +
                    cluster[0].Offset.ToString("X", CultureInfo.InvariantCulture) + "-0x" +
                    cluster[cluster.Count - 1].Offset.ToString("X", CultureInfo.InvariantCulture) +
                    "; excluded from pin-use findings.");
            };

            foreach (CallRecord call in calls)
            {
                if (cluster.Count != 0 && call.Offset - cluster[cluster.Count - 1].Offset > 0x40)
                {
                    inspectCluster();
                    cluster.Clear();
                }
                cluster.Add(call);
            }
            inspectCluster();
            return suppressed;
        }

        private static List<StackPinTuple> FindStackPinTuples(List<RvInstruction> instructions)
        {
            Dictionary<int, int> registerConstants = new Dictionary<int, int> { [0] = 0 };
            List<RecentStore> recentStores = new List<RecentStore>();
            Dictionary<string, StackPinTuple> candidates = new Dictionary<string, StackPinTuple>(StringComparer.Ordinal);

            Action considerRecent = () =>
            {
                if (recentStores.Count < 3)
                    return;
                for (int length = 5; length >= 3; length--)
                {
                    if (recentStores.Count < length)
                        continue;
                    List<RecentStore> subset = recentStores.Skip(recentStores.Count - length).ToList();
                    List<int> offsets = subset.Select(item => item.StackOffset).ToList();
                    List<int> values = subset.Select(item => item.Value).ToList();
                    List<int> instructionOffsets = subset.Select(item => item.InstructionOffset).ToList();
                    bool consecutive = true;
                    for (int offsetIndex = 1; offsetIndex < offsets.Count; offsetIndex++)
                    {
                        if (offsets[offsetIndex] != offsets[0] + offsetIndex)
                        {
                            consecutive = false;
                            break;
                        }
                    }
                    if (!consecutive || values.Any(value => value < 0 || value > 31) || values.Distinct().Count() != length)
                        continue;
                    if (instructionOffsets[instructionOffsets.Count - 1] - instructionOffsets[0] > 80)
                        continue;
                    string key = string.Join(",", offsets) + "|" + string.Join(",", values);
                    candidates[key] = new StackPinTuple
                    {
                        Offsets = offsets,
                        Values = values,
                        InstructionOffsets = instructionOffsets,
                    };
                    break;
                }
            };

            foreach (RvInstruction instruction in instructions)
            {
                if (instruction.Control)
                {
                    registerConstants = new Dictionary<int, int> { [0] = 0 };
                    recentStores.Clear();
                    continue;
                }

                if ((instruction.Kind == "li" || instruction.Kind == "lui") && instruction.Rd.HasValue && instruction.Imm.HasValue)
                {
                    registerConstants[instruction.Rd.Value] = instruction.Imm.Value;
                }
                else if (instruction.Kind == "mv" && instruction.Rd.HasValue && instruction.Rs1.HasValue)
                {
                    if (registerConstants.TryGetValue(instruction.Rs1.Value, out int value))
                        registerConstants[instruction.Rd.Value] = value;
                    else
                        registerConstants.Remove(instruction.Rd.Value);
                }
                else if (instruction.Kind == "addi" && instruction.Rd.HasValue && instruction.Rs1.HasValue && instruction.Imm.HasValue)
                {
                    if (registerConstants.TryGetValue(instruction.Rs1.Value, out int value))
                        registerConstants[instruction.Rd.Value] = value + instruction.Imm.Value;
                    else
                        registerConstants.Remove(instruction.Rd.Value);
                }
                else if (instruction.Kind == "store" && instruction.StoreWidth == 1 && instruction.Rs1 == 2 &&
                    instruction.Rs2.HasValue && instruction.Imm.HasValue)
                {
                    if (registerConstants.TryGetValue(instruction.Rs2.Value, out int value) && value >= 0 && value <= 31)
                    {
                        recentStores.Add(new RecentStore
                        {
                            StackOffset = instruction.Imm.Value,
                            Value = value,
                            InstructionOffset = instruction.Offset,
                        });
                        while (recentStores.Count > 8)
                            recentStores.RemoveAt(0);
                        considerRecent();
                    }
                }
                else if (instruction.Rd.HasValue)
                {
                    registerConstants.Remove(instruction.Rd.Value);
                }

                if (recentStores.Count != 0 && instruction.Offset - recentStores[recentStores.Count - 1].InstructionOffset > 96)
                    recentStores.Clear();
            }

            List<StackPinTuple> ordered = candidates.Values
                .OrderByDescending(item => item.Values.Count)
                .ThenBy(item => item.InstructionOffsets[0])
                .ToList();
            List<StackPinTuple> accepted = new List<StackPinTuple>();
            foreach (StackPinTuple candidate in ordered)
            {
                bool contained = accepted.Any(existing =>
                    candidate.InstructionOffsets[0] >= existing.InstructionOffsets[0] &&
                    candidate.InstructionOffsets[candidate.InstructionOffsets.Count - 1] <= existing.InstructionOffsets[existing.InstructionOffsets.Count - 1] &&
                    candidate.Values.Count < existing.Values.Count);
                if (!contained)
                    accepted.Add(candidate);
            }
            return accepted.OrderBy(item => item.InstructionOffsets[0]).ToList();
        }

        private static List<DigitalOutputCandidate> FindDigitalOutputCandidates(List<CallRecord> calls)
        {
            Dictionary<int, List<CallRecord>> grouped = new Dictionary<int, List<CallRecord>>();
            foreach (CallRecord call in calls)
            {
                int? pin = call.Args[0];
                if (!pin.HasValue || pin.Value < 0 || pin.Value > 31)
                    continue;
                if (!grouped.TryGetValue(call.Target, out List<CallRecord> records))
                {
                    records = new List<CallRecord>();
                    grouped[call.Target] = records;
                }
                records.Add(call);
            }

            List<DigitalOutputCandidate> results = new List<DigitalOutputCandidate>();
            foreach (KeyValuePair<int, List<CallRecord>> group in grouped)
            {
                List<CallRecord> records = group.Value;
                List<CallRecord> binaryRecords = records.Where(record => record.Args[1] == 0 || record.Args[1] == 1).ToList();
                if (records.Count < 5 || binaryRecords.Count < 4)
                    continue;
                List<int> recurrentPins = records
                    .GroupBy(record => record.Args[0].Value)
                    .Where(pinGroup => pinGroup.Count() >= 2)
                    .Select(pinGroup => pinGroup.Key)
                    .OrderBy(pin => pin)
                    .ToList();
                if (recurrentPins.Count < 2 || recurrentPins.Count > 8)
                    continue;

                Dictionary<string, PinPairCount> pairCounts = new Dictionary<string, PinPairCount>(StringComparer.Ordinal);
                binaryRecords = binaryRecords.OrderBy(record => record.Offset).ToList();
                for (int index = 0; index + 1 < binaryRecords.Count; index++)
                {
                    CallRecord first = binaryRecords[index];
                    CallRecord second = binaryRecords[index + 1];
                    if (second.Offset - first.Offset > 24 || first.Args[0] == second.Args[0] || first.Args[1] == second.Args[1])
                        continue;
                    int firstPin = Math.Min(first.Args[0].Value, second.Args[0].Value);
                    int secondPin = Math.Max(first.Args[0].Value, second.Args[0].Value);
                    string key = firstPin.ToString(CultureInfo.InvariantCulture) + ":" + secondPin.ToString(CultureInfo.InvariantCulture);
                    if (!pairCounts.TryGetValue(key, out PinPairCount count))
                    {
                        count = new PinPairCount { First = firstPin, Second = secondPin };
                        pairCounts[key] = count;
                    }
                    count.Count++;
                }

                results.Add(new DigitalOutputCandidate
                {
                    Target = group.Key,
                    Pins = recurrentPins,
                    CallCount = records.Count,
                    ResolvedBinaryCalls = binaryRecords.Count,
                    ComplementaryPairs = pairCounts.Values.OrderByDescending(item => item.Count).ToList(),
                });
            }

            return results
                .OrderByDescending(item => item.CallCount)
                .ThenByDescending(item => item.ResolvedBinaryCalls)
                .ThenBy(item => item.Target)
                .ToList();
        }

        private static bool TryFindFirmwareRegion(
            byte[] data,
            PartitionTableSummary partitionTable,
            out int start,
            out int end)
        {
            start = 0;
            end = 0;
            int searchFloor = 0;
            int searchCeiling = data.Length;
            if (partitionTable != null)
            {
                PartitionEntrySummary firmware = partitionTable.Entries.FirstOrDefault(item =>
                    string.Equals(item.Name, "FW", StringComparison.OrdinalIgnoreCase));
                if (firmware != null && firmware.Address < data.Length)
                {
                    long partitionEnd = (long)firmware.Address + firmware.Length;
                    searchFloor = (int)firmware.Address;
                    searchCeiling = (int)Math.Min(partitionEnd, data.Length);
                }
            }

            foreach (int searchStart in new[] { Math.Max(0x10000, searchFloor), searchFloor })
            {
                if (searchStart >= searchCeiling)
                    continue;
                int header = IndexOf(data, Bytes("BFNP"), searchStart, searchCeiling);
                while (header >= 0 && header + 124 <= searchCeiling)
                {
                    // BL602 boot headers place img_len at +120 and the linked
                    // payload in the following 4 KiB slot.
                    uint imageLength = ReadLe32(data, header + 120);
                    long payloadStart = (long)header + 0x1000;
                    long payloadEnd = payloadStart + imageLength;
                    if (imageLength >= 0x1000 && payloadStart < searchCeiling &&
                        payloadEnd > payloadStart && payloadEnd <= searchCeiling)
                    {
                        start = (int)payloadStart;
                        end = (int)payloadEnd;
                        return true;
                    }
                    header = IndexOf(data, Bytes("BFNP"), header + 4, searchCeiling);
                }
            }
            return false;
        }

        // BL602 XIP startup copies initialized data into SRAM. Resolve the
        // AUIPC/ADDI pairs for source, destination and exclusive end.
        private static long CopyAddress(byte[] data, int start, int relative, int register)
        {
            int site = start + relative;
            RvInstruction upper = DecodeRv32(ReadLe32(data, site), site);
            RvInstruction lower = DecodeRv32(ReadLe32(data, site + 4), site + 4);
            if (upper.Kind != "auipc" || lower.Kind != "addi" ||
                upper.Rd != register || lower.Rd != register || lower.Rs1 != register)
                return -1;
            return 0x23000000L + relative + upper.Imm.Value + lower.Imm.Value;
        }

        private static bool StartupCopy(byte[] data, int start, int end,
            out long file, out long ram, out long limit)
        {
            file = ram = limit = 0;
            // Look for an XIP-to-SRAM copy in the startup code. Earlier
            // loops may copy RAM to RAM or have an empty destination.
            for (int r = 24; r <= Math.Min(1024, end - start - 20); r += 2)
            {
                int p = start + r;
                if (ReadLe32(data, p) != 0x00c5fa63 || ReadLe32(data, p + 4) != 0x00052283 ||
                    ReadLe32(data, p + 8) != 0x0055a023 || ReadLe32(data, p + 12) != 0x05910511 ||
                    ReadLe32(data, p + 16) != 0xfec5eae3)
                    continue;
                long source = start + CopyAddress(data, start, r - 24, 10) - 0x23000000L;
                long dest = CopyAddress(data, start, r - 16, 11);
                long stop = CopyAddress(data, start, r - 8, 12);
                if (source < p + 20 || dest < 0x42000000L || stop > 0x42040000L ||
                    stop <= dest || source + stop - dest > end)
                    continue;
                if (file != 0)
                    return false;
                file = source;
                ram = dest;
                limit = stop;
            }
            return file != 0;
        }

        private static void ExtractSwitchTable(byte[] data, int start, int end,
            List<CallRecord> calls, Dictionary<int, ConfigApiProof> apis, List<RvInstruction> instructions, AnalysisResult result)
        {
            if (apis.Count == 0 || end - start < 0x100 || start < 0x1000 ||
                ReadLe32(data, start - 0x1000) != 0x504e4642 || ReadLe32(data, start - 0x1000 + 120) != end - start)
                return;
            if (!StartupCopy(data, start, end, out long file, out long ram, out long limit))
                return;

            // Same GPIO API, three loads from s0+0/2/4. Require the output,
            // output, input modes and skip-if-FF tests seen in this family.
            List<CallRecord> sites = calls.Where(c => apis.ContainsKey(c.Target)).ToList();
            int table = -1, count = 0;
            foreach (CallRecord call in sites)
            {
                int p = call.Offset - 8;
                if (p < start + 80 || p + 164 > file ||
                    apis[call.Target].Directions[1] != "output" ||
                    apis[call.Target].Directions[0] != "input" ||
                    ReadLe32(data, p) != 0x00044503 || ReadLe32(data, p + 4) != 0x460d4585 ||
                    ReadLe32(data, p + 30) != 0x00244503 || ReadLe32(data, p + 34) != 0x0ff00793 ||
                    ReadLe32(data, p + 38) != 0x00f50f63 || ReadLe32(data, p + 42) != 0x460d4585 ||
                    ReadLe32(data, p + 68) != 0x00444503 || ReadLe32(data, p + 72) != 0x0ff00793 ||
                    ReadLe32(data, p + 80) != 0x45814601 ||
                    !sites.Any(c => c.Target == call.Target && c.Offset == p + 46) ||
                    !sites.Any(c => c.Target == call.Target && c.Offset == p + 84))
                    continue;
                // The key skip branches to the loop increment or to the
                // first instruction after a single unrolled channel.
                int channels = 1;
                if (ReadLe32(data, p + 76) == 0x04f50363)
                {
                    RvInstruction bound = DecodeRvc(ReadLe16(data, p + 148), p + 148);
                    if (ReadLe16(data, p + 146) != 0x0905 || bound.Kind != "li" || bound.Rd != 15 ||
                        ReadLe16(data, p + 150) != 0x0419 || ReadLe32(data, p + 152) != 0x02048493 ||
                        ReadLe32(data, p + 156) != 0xf4f91be3 || ReadLe32(data, p - 14) != 0x00244703)
                        continue;
                    channels = bound.Imm ?? 0;
                    if (channels < 1 || channels > 23 || ReadLe16(data, p - 38) != 0x4901)
                        continue;
                }
                else if (ReadLe32(data, p + 76) != 0x04f50a63)
                    continue;

                // Follow the last two writes to s0, ignoring intervening
                // instructions that do not change the table pointer.
                RvInstruction lower = null, upper = null;
                for (int j = call.InstructionIndex - 1; j >= 0 && instructions[j].Offset >= p - 96; j--)
                {
                    RvInstruction op = instructions[j];
                    if (op.Call || op.Kind == "jr" || op.Kind == "j")
                        break;
                    if (op.Rd != 8 || op.Kind == "store")
                        continue;
                    if (lower == null)
                        lower = op;
                    else
                    {
                        upper = op;
                        break;
                    }
                }
                if (upper == null || upper.Kind != "lui" || lower.Kind != "addi" || lower.Rs1 != 8)
                    continue;
                long address = (long)upper.Imm.Value + lower.Imm.Value;
                if (address < ram || address + channels * 6 > limit)
                    continue;
                int candidate = (int)(file + address - ram);
                if (table >= 0 && (table != candidate || channels != count))
                    return;
                table = candidate;
                count = channels;
            }
            if (table < 0)
                return;
            HashSet<int> used = new HashSet<int>();
            for (int i = 0; i < count * 6; i += 2)
            {
                int pin = data[table + i];
                if (pin == 255 && i % 6 != 0)
                    continue;
                if (pin > 22 || !used.Add(pin) || data[table + i + 1] > 1)
                    return;
            }
            result.SwitchInitialisationCount = count;
            result.Notes.Add("Switch initialisation processes " + count + " channel(s) at table 0x" +
                table.ToString("X") + ". This counts firmware initialisation, not fitted relays.");
            string[] labels = { "Switch output", "Channel indicator candidate", "Key/input" };
            for (int i = 0; i < count * 6; i += 2)
            {
                int pin = data[table + i];
                if (pin == 255)
                    continue;
                int field = i % 6 / 2;
                AddFinding(result, pin, labels[field] + " " + (i / 6 + 1),
                    field == 1 ? Confidence.Medium : Confidence.High, "GPIO channel table",
                    "Startup data at 0x" + (table + i).ToString("X") +
                    ", GPIO init field +" + (field * 2) + (field == 1 ? " (secondary output)" : ""), false,
                    field == 0 ? Proof.ChannelOutput : field == 1 ? Proof.Secondary : Proof.TableInput);
            }
        }

        // Recognise specific RV32IMC idioms. The operands and linked addresses
        // come from the image. Unfamiliar compiler layouts fail closed.
        private sealed class PeripheralScan
        {
            private const int Xip = 0x23000000;
            private const string Source = "RV32 peripheral setup";
            private readonly byte[] data;
            private readonly int start, end;
            private readonly AnalysisResult result;
            private readonly Dictionary<int, CallRecord> calls;

            public PeripheralScan(byte[] data, int start, int end, List<CallRecord> calls, AnalysisResult result)
            {
                this.data = data;
                this.start = start;
                this.end = end;
                this.result = result;
                this.calls = calls.Where(c => c.Target >= start && c.Target < end).ToDictionary(c => c.Offset);
            }

            private bool Fits(int p, int length)
            {
                return p >= start && length >= 0 && p <= end - length;
            }

            private bool Word(int p, uint expected)
            {
                return Fits(p, 4) && ReadLe32(data, p) == expected;
            }

            private bool Half(int p, ushort expected)
            {
                return Fits(p, 2) && ReadLe16(data, p) == expected;
            }

            private int Target(int p)
            {
                return calls.TryGetValue(p, out CallRecord c) ? c.Target : -1;
            }

            private int Arg(int p, int index)
            {
                return calls.TryGetValue(p, out CallRecord c) ? c.Args[index] ?? -1 : -1;
            }

            private static bool Pin(int value)
            {
                return value >= 0 && value <= 22;
            }

            private int SmallConstant(int p, int reg)
            {
                if (!Fits(p, 2))
                    return -1;
                RvInstruction op = DecodeRvc(ReadLe16(data, p), p);
                return op.Kind == "li" && op.Rd == reg ? op.Imm ?? -1 : -1;
            }

            private int Address(int hi, int lo, int reg, int dest)
            {
                if (!Fits(hi, 4) || !Fits(lo, 4))
                    return -1;
                RvInstruction a = DecodeRv32(ReadLe32(data, hi), hi);
                RvInstruction b = DecodeRv32(ReadLe32(data, lo), lo);
                if (a.Kind != "lui" || a.Rd != reg || b.Kind != "addi" ||
                    b.Rs1 != reg || b.Rd != dest)
                    return -1;
                return unchecked(a.Imm.Value + b.Imm.Value);
            }

            private bool Literal(int address, string value)
            {
                long pos = (long)start + address - Xip;
                if (pos < start || pos >= end - value.Length)
                    return false;
                for (int i = 0; i < value.Length; i++)
                    if (data[(int)pos + i] != value[i])
                        return false;
                return data[(int)pos + value.Length] == 0;
            }

            // A loop formatting channel%d_pin proves the reader bound only.
            // Even the later output setup may iterate over empty variant slots.
            private void ChannelLoops()
            {
                if (IndexOf(data, Bytes("channel%d_pin"), start, end) < 0)
                    return;
                var bounds = new HashSet<int>();
                var readers = new HashSet<int>();
                foreach (var call in calls.Values)
                {
                    int p = call.Offset - 6;
                    if (!Fits(p - 26, 72) || !Half(p - 26, 0x4481) || !Half(p - 2, 0x8626) ||
                        !Word(p - 14, 0x02800613) || Target(p + 18) < 0 ||
                        !Word(p + 10, 0x451245b2))
                        continue;
                    RvInstruction fmt = DecodeRv32(ReadLe32(data, p), p);
                    if (fmt.Rs1 == null || !Literal(Address(p - 24, p, fmt.Rs1.Value, 11), "channel%d_pin"))
                        continue;
                    int inc = p + (Half(p + 34, 0x0485) ? 34 : 36);
                    if (!Half(inc, 0x0485))
                        continue;
                    int back = inc + (Half(inc + 2, 0x0911) ? 4 : 2);
                    RvInstruction branch = DecodeRv32(ReadLe32(data, back), back);
                    if (branch.BranchKind != "ne" || branch.Rs1 != 9 || branch.Rs2 == null ||
                        branch.Target != p - 14 || (branch.Rs2 != 18 && branch.Rs2 != 19))
                        continue;
                    int bound = SmallConstant(p - 16, branch.Rs2.Value);
                    if (bound < 1 || bound > 23)
                        continue;
                    bounds.Add(bound);
                    result.Notes.Add("Channel reader at 0x" + p.ToString("X") + " scans " + bound +
                        " slot(s). A reader limit does not determine the active count.");
                    // Recognise the word-array reader used by the packed GPIO setup below.
                    if (bound == 4 && Word(p - 294, 0xd4a27159) && Half(p - 280, 0x842a) &&
                        Word(p + 52, 0xcc50cc0c) && Word(p + 56, 0xd058d014))
                        readers.Add(p - 294);
                }
                if (bounds.Count == 1)
                    result.ChannelReaderCapacity = bounds.First();
                if (readers.Count == 0)
                    return;
                foreach (var call in calls.Values)
                {
                    int q = call.Offset + 4;
                    if (!readers.Contains(call.Target) || !Fits(q, 70) ||
                        !Half(q, 0x4c9c) || !Word(q + 10, 0x00f10423) || !Half(q + 14, 0x4cdc) ||
                        !Half(q + 16, 0x4909) || !Word(q + 20, 0x00f104a3) || !Half(q + 24, 0x509c) ||
                        !Word(q + 26, 0x00f10523) || !Word(q + 30, 0x448150dc) || !Word(q + 34, 0x00f105a3) ||
                        !Word(q + 38, 0x97a6003c) || !Word(q + 42, 0x0007c783) ||
                        !Word(q + 46, 0x012102a3) || !Word(q + 50, 0x01210323) ||
                        !Word(q + 54, 0x00f10223) || !Word(q + 58, 0x04854512) ||
                        !Word(q + 66, 0xff3492e3) || !Word(Target(q + 62), 0x00855793))
                        continue;
                    int n = SmallConstant(q + 18, 19);
                    if (n > 0 && n <= 4)
                        result.Notes.Add("Setup loop at 0x" + (q + 38).ToString("X") + " passes " + n +
                            " output slot(s) to the GPIO wrapper. Unused values may also be passed.");
                }
            }

            private void Row(int pin, string role, string evidence, Confidence level = Confidence.Medium, Proof kind = Proof.Driver)
            {
                AddFinding(result, pin, role, level, Source, evidence, false, kind);
            }

            public void Run(List<string> layouts, List<CallRecord> orderedCalls, List<StackPinTuple> tuples)
            {
                if (start < 4096 || !Fits(start, 0x100) ||
                    ReadLe32(data, start - 4096) != 0x504e4642 ||
                    ReadLe32(data, start - 4096 + 120) != end - start)
                    return;
                ChannelLoops();
                LightingTable(layouts);
                DirectLighting(orderedCalls);
                tuples.RemoveAll(PulseSetup);
                PwmDescriptors();
                if (IndexOf(data, Bytes("bl0937.c"), start, end) >= 0)
                    PulseDefaults();
                if (IndexOf(data, Bytes("AT+WATER_LAMP=OK"), start, end) >= 0)
                    FactoryWrites();
                TwoWire();
                if (IndexOf(data, Bytes("doit_cht8315"), start, end) >= 0)
                    Sensor();
                if (IndexOf(data, Bytes("__pixel_thread"), start, end) >= 0)
                    PixelSpi();
                if (IndexOf(data, Bytes("cse7759b.c"), start, end) >= 0)
                    MeterUart();
                if (IndexOf(data, Bytes("wifi_led"), start, end) >= 0)
                    SwitchDefaults();
            }

            // The application reads five comma-separated slot characters,
            // then walks {slot, gpio, pwm_channel} triples in the same order.
            // The water-lamp test list is unrelated to this table.
            private bool ReadsLightSlots()
            {
                foreach (CallRecord read in calls.Values)
                {
                    if (!Literal(Arg(read.Offset, 2), "output_chl"))
                        continue;
                    int n = read.Offset + 4;
                    if (!Fits(n, 88))
                        continue;
                    int length = Half(n + 8, 0x47a5) ? n + 8 : n + 10;
                    if (!Half(length, 0x47a5))
                        continue;
                    // Check all five unsigned byte loads and slot stores,
                    // allowing unrelated instructions between them.
                    int count = 0, src = -1, dst = -1, value = -1;
                    for (int at = length + 6; at < length + 62; at += 4)
                    {
                        uint op = ReadLe32(data, at);
                        int rs = (int)(op >> 15) & 31;
                        if (value < 0 && (op & 0x707f) == 0x4003 && op >> 20 == 2 * count)
                        {
                            if (count > 0 && rs != src)
                                break;
                            src = rs;
                            value = (int)(op >> 7) & 31;
                        }
                        else if (value >= 0 && (op & 0xfe00707f) == 0x23 &&
                            ((op >> 20) & 31) == value && ((op >> 7) & 31) == count + 2)
                        {
                            if (count > 0 && rs != dst)
                                break;
                            dst = rs;
                            value = -1;
                            if (++count == 5)
                                return true;
                        }
                    }
                }
                return false;
            }

            private void LightingTable(List<string> layouts)
            {
                if (layouts.Count == 0)
                    return;
                string layout = layouts[0];
                if (layouts.Any(x => x != layout) || layout.Length != 9 || !ReadsLightSlots())
                    return;
                string[] slots = layout.Split(',');
                const string order = "RGBCW";
                if (slots.Length != 5 || slots.Any(x => x.Length != 1 || (x != "0" && !order.Contains(x))) ||
                    slots.Where(x => x != "0").GroupBy(x => x).Any(g => g.Count() > 1))
                    return;

                int table = -1;
                foreach (CallRecord copy in calls.Values)
                {
                    int p = copy.Offset, loop = p + 30;
                    if (Arg(p, 2) != 15 || !Word(p + 12, 0x04700a93) || !Word(p + 16, 0x04200b13) ||
                        !Word(p + 20, 0x04300b93) || !Word(p + 24, 0x05700c13) || !Half(p + 28, 0x4a15) ||
                        !Word(loop, 0x0029c783) || !Word(loop + 4, 0x01578663) || !Word(loop + 8, 0x0ef7f713))
                        continue;
                    // Two HAL layouts place the channel in different fields.
                    bool compact = Word(loop + 20, 0x02f10c23);
                    int init = loop + (compact ? 52 : 56), white = init + 42;
                    if (!Word(loop + 12, compact ? 0x05671963u : 0x05671b63u) ||
                        !Word(white, 0x01778463) || !Word(white + 4, 0xfd879be3) ||
                        !LightFields(loop + 16, compact, false) || !LightFields(white + 8, compact, true) ||
                        Target(init - 8) != copy.Target || Target(init) < 0 || !Word(init - 4, 0x850a85a6) ||
                        !Half(init + 4, 0x0485) || !Word(init + 10, 0x040d0985) ||
                        !Word(init + 14, compact ? 0xfb449fe3u : 0xfb449de3u))
                        continue;
                    int pos = FlashPosition(Arg(p, 1), 15);
                    if (pos < 0 || (table >= 0 && table != pos))
                        return;
                    table = pos;
                }
                if (table < 0)
                    return;
                var channels = new HashSet<int>();
                for (int i = 0; i < 5; i++)
                {
                    int pos = table + 3 * i, pin = data[pos + 1], channel = data[pos + 2];
                    if (data[pos] != i || (slots[i] != "0" &&
                        (!Pin(pin) || channel != pin % 5 || !channels.Add(channel))))
                        return;
                }
                foreach (char colour in order)
                {
                    int slot = Array.IndexOf(slots, colour.ToString());
                    if (slot < 0)
                        continue;
                    int pos = table + 3 * slot;
                    AddFinding(result, data[pos + 1], "PWM lighting output " + (order.IndexOf(colour) + 1) +
                        " (" + colour + ")", Confidence.High, "PWM table and DTB",
                        "output_chl slot " + (slot + 1) + " selects " + colour + " at 0x" + pos.ToString("X") +
                        ", PWM channel " + data[pos + 2] + ". Runtime settings may override the DTB.", false, Proof.Driver);
                }
            }

            private bool LightFields(int at, bool compact, bool white)
            {
                if (!Word(at, 0x00144783))
                    return false;
                if (compact)
                    return Word(at + 4, 0x02f10c23) && Word(at + 8, 0x00244783) && Word(at + 12, 0x02f10e23);
                return Word(at + 4, 0x00244703) && Word(at + 8, 0x02f10a23) &&
                    Word(at + 12, 0x02f10e23) && Word(at + (white ? 16 : 20), 0x02e10c23);
            }

            // A second call sequence supplies GPIOs as a1 to the duty
            // updater. Check the same lookup table and PWM API, including
            // the final tail call. A shared table alone earns no credit.
            private int DutySequence(List<CallRecord> setup, int table, int dutyApi)
            {
                if (setup.Count != 5 || dutyApi < 0)
                    return -1;
                foreach (CallRecord call in calls.Values)
                {
                    int site = call.Offset, wrapper = call.Target;
                    if ((site <= setup[4].Offset && site + 44 >= setup[0].Offset) || Arg(site, 1) != setup[0].Args[0] ||
                        !Half(wrapper, 0xe501) || !Word(wrapper + 12, 0x85aa842e) ||
                        !Half(wrapper + 16, 0x8522))
                        continue;
                    int update = Target(wrapper + 20);
                    if (update < 0 || !Word(update + 6, 0x02f585b3) || FlashPosition(Address(update + 18, update + 22, 15, 15), 23) != table ||
                        !Half(update + 26, 0x953e) || !Word(update + 28, 0x00054503) ||
                        !Word(update + 34, 0x02e5d5b3) || !Fits(update + 38, 4) || !Fits(site + 44, 4))
                        continue;
                    RvInstruction duty = DecodeRv32(ReadLe32(data, update + 38), update + 38);
                    RvInstruction last = DecodeRv32(ReadLe32(data, site + 44), site + 44);
                    if (duty.Kind != "j" || duty.Target != dutyApi || last.Kind != "j" ||
                        last.Target != wrapper || SmallConstant(site + 40, 11) != setup[4].Args[0] ||
                        !Half(site + 42, 0x6105))
                        continue;
                    if (Enumerable.Range(1, 3).All(i => Target(site + i * 8) == wrapper &&
                        Arg(site + i * 8, 1) == setup[i].Args[0]))
                        return site;
                }
                return -1;
            }

            // The wrapper translates GPIO to a channel through a byte LUT.
            // Confirm the channel limit and the pin's path into mux 8.
            private void DirectLighting(List<CallRecord> sites)
            {
                for (int i = 0; i < sites.Count; )
                {
                    int first = i++, p = sites[first].Target;
                    while (i < sites.Count && sites[i].Target == p &&
                        sites[i].Offset - sites[i - 1].Offset <= 40)
                        i++;
                    if (i - first > 5 || !Fits(p, 62))
                        continue;
                    if (!Half(p + 10, 0x97aa) || !Word(p + 14, 0x0007c403) ||
                        !Word(p + 24, 0x0ff00793) || !Word(p + 54, 0x852285ca))
                        continue;
                    int table = FlashPosition(Address(p, p + 4, 15, 15), 23);
                    int init = Target(p + 58);
                    if (table < 0 || init < 0 || !Half(init + 12, 0x4791) || !Word(init + 16, 0x06a7e163) ||
                        !Word(init + 70, 0x0ff97593) || !Fits(init + 76, 2))
                        continue;
                    RvInstruction link = DecodeRvc(ReadLe16(data, init + 76), init + 76);
                    int mux = link.Target ?? -1;
                    if (!link.Call || mux < 0 || !Half(mux + 34, 0x47a1) || !Word(mux + 36, 0x00f100a3) ||
                        !Word(mux + 54, 0x00b10023))
                        continue;
                    var run = sites.GetRange(first, i - first);
                    if (run.Any(c => !Pin(c.Args[0] ?? -1) || data[table + c.Args[0].Value] != c.Args[0].Value % 5) ||
                        run.Select(c => c.Args[0].Value % 5).Distinct().Count() != run.Count)
                        continue;
                    int dutySite = DutySequence(run, table, Target(p + 42));
                    for (int j = 0; j < run.Count; j++)
                    {
                        int pin = run[j].Args[0].Value;
                        AddFinding(result, pin, "PWM lighting output " + (j + 1) + " (call order)",
                            Confidence.High, "PWM calls and channel table",
                            "Call at 0x" + run[j].Offset.ToString("X") + " selects PWM" + pin % 5 +
                            " via 0x" + (table + pin).ToString("X") + ". Colour order unresolved.", false, Proof.DirectPwm, null, dutySite);
                    }
                }
            }

            // A stack tuple alone is ambiguous. Follow the copied meter
            // configuration through its type dispatch and GPIO consumers.
            private bool PulseSetup(StackPinTuple tuple)
            {
                if (tuple.Values.Count != 3 || !tuple.Values.All(Pin))
                    return false;
                int p = tuple.InstructionOffsets[0];
                if (!Word(p - 6, 0xc4be4785) || !Word(p, 0x04f10623) ||
                    !Word(p + 6, 0x04f106a3) || !Word(p + 20, 0x04f10723) ||
                    tuple.InstructionOffsets[1] != p + 6 || tuple.InstructionOffsets[2] != p + 20 ||
                    !Word(p + 28, 0x03800613) || !Word(p + 32, 0x850a00ac) ||
                    Target(p + 36) < 0 || !Half(p + 48, 0x850a))
                    return false;
                int dispatch = Target(p + 50);
                if (dispatch < 0 || !Word(dispatch + 10, 0x00052903) ||
                    !Word(dispatch + 18, 0x00454503) || !Word(dispatch + 22, 0x00544583) ||
                    !Word(dispatch + 26, 0x00644603) || !Word(dispatch + 36, 0x04f90f63) ||
                    !Word(dispatch + 130, 0x46814705) || !Half(dispatch + 134, 0xbf55))
                    return false;

                // Third argument is the output. First two use separate
                // descriptors and register callbacks via the same IRQ API.
                int gpio = Target(dispatch + 58);
                if (gpio < 0 || !Fits(gpio, 274) || !Half(gpio + 104, 0x4711) ||
                    !Word(gpio + 114, 0x00c78023) || Target(gpio + 124) < 0 ||
                    Target(gpio + 154) != Target(gpio + 124) || Target(gpio + 182) != Target(gpio + 124) ||
                    !Word(gpio + 146, 0x00e78023) || !Word(gpio + 174, 0x00e78023) ||
                    !Word(gpio + 150, 0x0147a223) || !Word(gpio + 178, 0x0147a223) ||
                    Target(gpio + 214) < 0 || Target(gpio + 234) < 0)
                    return false;
                // Cross-check the two input stores against the reloads.
                for (int i = 0; i < 2; i++)
                {
                    int store = gpio + (i == 0 ? 88 : 118), load = gpio + (i == 0 ? 128 : 158);
                    RvInstruction save = DecodeRv32(ReadLe32(data, store), store);
                    RvInstruction read = DecodeRv32(ReadLe32(data, load), load);
                    if (save.StoreWidth != 1 || save.Rs2 != 10 + i || save.Rs1 != (i == 0 ? 9 : 21) ||
                        read.Kind != "load" || read.Rd != 14 || read.Rs1 != save.Rs1 || read.Imm != save.Imm)
                        return false;
                }
                int cal = Target(gpio + 186);
                if (!Literal(Address(cal + 2, cal + 12, 10, 10), "dh_measure_mp"))
                    return false;
                RvInstruction irq = DecodeRv32(ReadLe32(data, gpio + 270), gpio + 270);
                int cf = FlashPosition(Arg(gpio + 234, 2), 56);
                int cf1 = FlashPosition(Address(gpio + 256, gpio + 262, 12, 12), 32);
                if (irq.Kind != "j" || irq.Target != Target(gpio + 234) || cf < 0 || cf1 < 0 ||
                    cf == cf1 || Target(cf + 4) < 0 || Target(cf + 4) != Target(cf1 + 16) ||
                    !Word(cf + 48, 0x07054398) || !Half(cf + 52, 0xc398))
                    return false;

                string[] roles = { "CF metering input", "CF1 metering input", "SEL output" };
                for (int i = 0; i < 3; i++)
                    AddFinding(result, tuple.Values[i], "BL0937-compatible " + roles[i], Confidence.High,
                        "Pulse meter setup", "Configuration byte at 0x" + tuple.InstructionOffsets[i].ToString("X") +
                        " reaches " + (i == 2 ? "selector output" : "timing callback 0x" +
                        (i == 0 ? cf : cf1).ToString("X")) + ". Verify meter IC on board.", false, Proof.Driver);
                return true;
            }

            // A descriptor referenced only by a duty update is insufficient.
            // Follow the actual init wrapper into a modulo-5 checked PWM API.
            private void PwmDescriptors()
            {
                if (!StartupCopy(data, start, end, out long src, out long ram, out long limit))
                    return;
                var descriptors = new Dictionary<int, int>();
                foreach (CallRecord init in calls.Values)
                {
                    int api = init.Target, site = init.Offset;
                    // lbu channel, lbu GPIO, remu by five, reject mismatch.
                    if (!Word(api + 30, 0x00054483) || !Half(api + 34, 0x4791) ||
                        !Word(api + 44, 0x00444703) || !Half(api + 48, 0x4795) ||
                        !Word(api + 50, 0x02f777b3) || !Word(api + 54, 0x02f49e63) ||
                        !Word(api + 60, 0x00e10423) || !Half(site - 6, 0xc7c8))
                        continue;
                    int hw = Target(api + 74);
                    // (0x02000521 + channel) << 5 = 0x4000A420 + 32*channel.
                    if (!Word(hw, 0x020007b7) || !Word(hw + 4, 0x52178793) ||
                        !Word(hw + 8, 0x079697aa))
                        continue;
                    int cfg = Address(api, api + 4, 15, 15);
                    if (cfg < ram || cfg + 6L > limit || data[(int)(src + cfg - ram + 1)] != 8 ||
                        !Word(api + 8, 0xd7834398) || !Half(api + 22, 0xc43a))
                        continue;
                    // Follow AUIPC/JALR to the relocated GLB_GPIO_Init.
                    int far = api + 64;
                    if (!Fits(far, 8))
                        continue;
                    RvInstruction auipc = DecodeRv32(ReadLe32(data, far), far);
                    RvInstruction jalr = DecodeRv32(ReadLe32(data, far + 4), far + 4);
                    if (auipc.Kind != "auipc" || auipc.Rd != 1 || jalr.Kind != "jalr" ||
                        jalr.Rd != 1 || jalr.Rs1 != 1)
                        continue;
                    long gpio = (Xip + (long)(far - start) + auipc.Imm.Value + jalr.Imm.Value) & ~1L;
                    if (gpio < ram || gpio + 42 > limit)
                        continue;
                    int glb = (int)(src + gpio - ram);
                    if (!Word(glb, 0x00054703) || !Word(glb + 4, 0x400007b7) ||
                        !Word(glb + 8, 0x19078693) || !Word(glb + 38, 0x10078793))
                        continue;
                    int wrapper = site - 20;
                    int ptr = Address(wrapper + 4, site - 4, 8, 10);
                    if (ptr < ram || ptr + 20L > limit ||
                        Address(wrapper + 4, site - 10, 8, 15) != ptr ||
                        !calls.Values.Any(c => c.Target == wrapper && c.Args[0] > 0))
                        continue;
                    int pos = (int)(src + ptr - ram);
                    int ch = data[pos], pin = data[pos + 4];
                    if (!Pin(pin) || pin % 5 != ch)
                        continue;
                    descriptors[ptr] = pin;
                    Row(pin, "PWM output (channel " + ch + ")",
                            "Descriptor 0x" + pos.ToString("X") + " passed at 0x" + site.ToString("X") +
                            " to GPIO%5 checked init with mux 8 and PWM register access.", Confidence.High);
                }
                DefaultColours(descriptors);
            }

            private int FlashPosition(long address, int size)
            {
                long file = start + address - Xip;
                return file >= start && file <= end - size ? (int)file : -1;
            }

            // Recover only the missing-key default. The GPIO assignments are
            // independent of the logical colour order and survive a failed match.
            private void DefaultColours(Dictionary<int, int> descriptors)
            {
                if (descriptors.Count != 3 || IndexOf(data, Bytes("__light_set_rgbwc_color"), start, end) < 0)
                    return;
                foreach (CallRecord read in calls.Values)
                {
                    int p = read.Offset;
                    if (Arg(p, 2) != 20 || !Literal(Arg(p, 0), "KEY_SORT") || !Half(p + 4, 0xe11d) ||
                        !Word(p - 8, 0x02c40593) || !Word(p + 42, 0x5c145c58) ||
                        !Word(p + 46, 0x580c5850) || !Half(p + 50, 0x5448))
                        continue;
                    int sort = Target(p + 56), first = sort + 214, setter = Target(first);
                    if (sort < 0 || setter < 0 || !Half(sort + 22, 0x8aaa) ||
                        !Word(sort + 26, 0x89b28a2e) || !Word(sort + 30, 0x84ba8936) ||
                        !Word(setter, 0x4791157d) || !Half(setter + 30, 0x8702))
                        continue;
                    int table = FlashPosition(Address(setter + 8, setter + 12, 15, 15), 20);
                    if (table < 0)
                        continue;
                    // Five c.li/c.sw pairs supply logical indices. Five calls
                    // bind those indices to physical PWM channel numbers.
                    int[] loads = { 6, 10, 14, 18, 26 };
                    ushort[] stores = { 0xd45c, 0xd81c, 0xd85c, 0xdc1c, 0xdc5c };
                    ushort[] moves = { 0x8556, 0x8552, 0x854e, 0x854a, 0x8526 };
                    int[] channels = Enumerable.Repeat(-1, 5).ToArray();
                    for (int i = 0; i < 5; i++)
                    {
                        int index = SmallConstant(p + loads[i], 15) - 1;
                        int site = first + 8 * i, ch = Arg(site, 1);
                        if (index < 0 || index >= 5 || ch < 0 || ch >= 5 ||
                            !Half(p + loads[i] + 2, stores[i]) || Target(site) != setter ||
                            !Half(site - 4, moves[i]))
                            break;
                        int handler = FlashPosition(ReadLe32(data, table + index * 4), 4);
                        if (handler < 0 || !Word(handler, 0x02b78223u + (uint)(index << 7)))
                            break;
                        channels[index] = ch;
                    }
                    if (channels.Min() < 0 || channels.Distinct().Count() != 5)
                        continue;
                    int[] rgb = ResolveRgbDispatch(channels, descriptors);
                    if (rgb == null)
                        continue;
                    result.Notes.Add("Compiled RGB fallback (KEY_SORT read at 0x" + p.ToString("X") +
                        "): red GPIO" + rgb[0] + ", green GPIO" + rgb[1] + ", blue GPIO" + rgb[2] +
                        ". Stored settings or a later command can change the order. Verify on the board.");
                    return;
                }
            }

            private int[] ResolveRgbDispatch(int[] channels, Dictionary<int, int> descriptors)
            {
                foreach (CallRecord write in calls.Values)
                {
                    int p = write.Offset;
                    // The three update paths load colour values and channel
                    // indices from corresponding RGBWC structure fields.
                    if (!Word(p - 4, 0x02444503) || !Word(p - 32, 0x00c44503) ||
                        !Word(p + 116, 0x02544503) || !Word(p + 86, 0x00d44503) ||
                        !Word(p + 236, 0x02644503) || !Word(p + 206, 0x00e44503) ||
                        Target(p + 120) != write.Target || Target(p + 240) != write.Target ||
                        !Fits(write.Target + 42, 4))
                        continue;
                    int tail = write.Target + 42;
                    RvInstruction jump = DecodeRv32(ReadLe32(data, tail), tail);
                    if (jump.Kind != "j" || !jump.Target.HasValue)
                        continue;
                    int dispatch = jump.Target.Value;
                    if (!Half(dispatch + 30, 0x8782) || !Half(dispatch + 28, 0x4651))
                        continue;
                    int lut = FlashPosition(Address(dispatch + 14, dispatch + 20, 15, 15), 20);
                    if (lut < 0)
                        continue;
                    int[] pins = new int[3];
                    for (int i = 0; i < 3; i++)
                    {
                        int handler = FlashPosition(ReadLe32(data, lut + 4 * channels[i]), 8);
                        int ptr = Address(handler, handler + 4, 11, 11);
                        if (handler < 0 || !descriptors.TryGetValue(ptr, out pins[i]) ||
                            pins[i] % 5 != channels[i])
                            return null;
                    }
                    return pins;
                }
                return null;
            }

            private void TwoWire()
            {
                // Shift the MSB into the write value, clock high then low,
                // loop eight times, then release the data line for input.
                foreach (CallRecord write in calls.Values)
                {
                    int p = write.Offset;
                    if (!Half(p - 8, 0x4921) || !Word(p - 6, 0x0079d593) ||
                        !Word(p + 32, 0x0986197d) || !Word(p + 50, 0xfc0914e3))
                        continue;
                    int dat = Arg(p, 0), clk = Arg(p + 14, 0);
                    if (!Pin(dat) || !Pin(clk) || dat == clk ||
                        !Word(p - 24, 0x00044983) || Target(p - 20) != Target(p + 58) ||
                        Arg(p - 20, 0) != dat || Arg(p - 20, 1) != 0 ||
                        Arg(p - 12, 0) != clk || Target(p - 12) != write.Target ||
                        Target(p + 14) != write.Target || Target(p + 28) != write.Target ||
                        Arg(p + 14, 1) != 1 || Arg(p + 28, 1) != 0 || Arg(p + 28, 0) != clk ||
                        Arg(p + 58, 0) != dat || Arg(p + 58, 1) != 1 ||
                        Target(p + 66) != write.Target || Arg(p + 66, 0) != dat ||
                        !HasUse(dat, "GPIO input configuration") || !HasUse(dat, "GPIO output use") ||
                        !HasUse(clk, "GPIO output use"))
                        continue;
                    string evidence = "Byte loop at 0x" + (p - 6).ToString("X") +
                        " writes MSB first, pulses clock and releases data. IC type unresolved.";
                    Row(clk, "Two-wire clock candidate", evidence);
                    Row(dat, "Two-wire data candidate", evidence);
                }
            }

            private bool HasUse(int pin, string prefix)
            {
                return result.Findings.Any(f => f.Pin == pin && f.Function.StartsWith(prefix, StringComparison.Ordinal));
            }

            private void Sensor()
            {
                foreach (CallRecord call in calls.Values)
                {
                    int p = call.Offset, init = call.Target;
                    int sda = Arg(p, 0), scl = Arg(p, 1);
                    if (!Pin(sda) || !Pin(scl) || sda % 2 != 1 || scl % 2 != 0 ||
                        !Literal(Address(init + 24, init + 32, 12, 12), "doit_cht8315"))
                        continue;
                    int bus = Target(init + 14);
                    // Odd SDA, even SCL. HOSAL stores frequency at +8, SCL/SDA at +12/+13.
                    if (!Word(bus + 10, 0x00157913) || !Word(bus + 18, 0x0015f413) ||
                        !Half(bus + 28, 0x6761) || !Word(bus + 34, 0x6a070713) ||
                        !Half(bus + 38, 0xc798) || !Word(bus + 40, 0x00a786a3) ||
                        !Word(bus + 62, 0x00b78623) || Target(bus + 66) < 0)
                        continue;
                    string why = "CHT8315 init at 0x" + p.ToString("X") +
                        " passes SDA/SCL to 100 kHz HOSAL setup at 0x" + bus.ToString("X") + ".";
                    Row(sda, "CHT8315 SDA candidate", why);
                    Row(scl, "CHT8315 SCL candidate", why);
                    // Companion roles require the same startup sequence and a
                    // common direction API. Neither role follows from I2C alone.
                    int input = Target(p - 26), led = Target(p - 40);
                    int key = Arg(p - 26, 0), light = Arg(led + 10, 0);
                    if (!Pin(key) || !Pin(light) || new[] { key, light, sda, scl }.Distinct().Count() != 4 ||
                        !Word(input + 10, 0x4581460d) || !Half(input + 18, 0x892a) ||
                        !Word(input + 26, 0x0087a823) || Target(input + 20) != Target(led + 10) ||
                        Arg(led + 10, 1) != 1 || Arg(led + 18, 0) != light ||
                        !HasUse(light, "GPIO output configuration") || !HasUse(light, "GPIO output use"))
                        continue;
                    Row(key, "Button candidate", "Input with callback at 0x" + (p - 26).ToString("X") +
                        " in sensor startup. Role suggested by related boards.");
                    Row(light, "Status LED candidate", "Output setup and write at 0x" + led.ToString("X") +
                        " in sensor startup. Role suggested by related boards.");
                }
            }

            private void PixelSpi()
            {
                foreach (CallRecord task in calls.Values)
                {
                    if (!Literal(task.Args[1] ?? -1, "__pixel_thread") || !task.Args[0].HasValue)
                        continue;
                    long thread = (long)task.Args[0].Value - Xip + start;
                    if (thread < start || thread >= end)
                        continue;
                    foreach (CallRecord entry in calls.Values.Where(c => c.Offset >= thread && c.Offset < thread + 96))
                    {
                        int setup = entry.Target;
                        // Configuration object: store two immediate pin bytes,
                        // master mode and frequency. Follow the object into init.
                        if (!Word(setup + 20, 0x04f505a3) || !Word(setup + 26, 0x04f506a3) ||
                            !Half(setup + 30, 0x4785) || !Word(setup + 32, 0x04f50123) ||
                            Address(setup + 36, setup + 40, 15, 15) <= 0 || !Half(setup + 44, 0xc17c) || !Half(setup + 54, 0x842a))
                            continue;
                        int clk = SmallConstant(setup + 18, 15), dat = SmallConstant(setup + 24, 15);
                        int init = Target(setup + 56);
                        if (!Pin(clk) || !Pin(dat) || clk % 4 != 3 || dat % 4 != 0 ||
                            !Word(init + 16, 0x04b54783) || !Word(init + 24, 0x00f10623) ||
                            !Word(init + 28, 0x04d54783) || !Word(init + 36, 0x00f106a3) ||
                            Arg(init + 40, 0) != 4 || Arg(init + 40, 2) != 2 ||
                            !Word(init + 48, 0x45054785) || !Half(init + 56, 0x4501) ||
                            !Word(init + 44, 0x04244703) || !Word(init + 52, 0x00f70363))
                            continue;
                        int mux = Target(init + 40), master = Target(init + 58);
                        if (!Word(mux + 18, 0x00a104a3) || !Word(mux + 58, 0x00044783) ||
                            !Word(mux + 66, 0x00f10423) || !Word(master, 0x400006b7) ||
                            !Word(master + 4, 0x0806a783) || !Half(master + 14, 0x0532) ||
                            !Word(master + 18, 0x08a6a023))
                            continue;
                        string why = "Pixel task calls 0x" + setup.ToString("X") +
                            ". Fields +75/+77 reach SPI mux 4 and GLB master setup. Clock need not be wired.";
                        Row(clk, "Pixel SPI clock (configured)", why, Confidence.Medium, Proof.Conditional);
                        Row(dat, "Pixel data candidate", why);
                    }
                }
            }

            private void FactoryWrites()
            {
                foreach (CallRecord timer in calls.Values)
                {
                    int p = timer.Offset;
                    if (!Literal(Arg(p, 0), "water lamp timer") ||
                        !Literal(Arg(p + 34, 0), "AT+WATER_LAMP=OK\r\n"))
                        continue;
                    int writer = Target(p - 62);
                    int[] sites = { p - 62, p - 54, p - 46, p - 38 };
                    int[] pins = sites.Select(s => Arg(s, 0)).ToArray();
                    if (writer < 0 || !sites.All(s => Target(s) == writer && Arg(s, 1) == 0) ||
                        !pins.All(Pin) || pins.Distinct().Count() != 4)
                        continue;
                    result.FactoryPins.UnionWith(pins);
                    result.Notes.Add("AT+WATER_LAMP test writes GPIOs " + string.Join(", ", pins) +
                        ". These writes alone do not identify normal product roles.");
                }
            }

            // Follow a non-null property return through its load and endian
            // conversion. Bind each name to its own destination register.
            private int MeterStore(CallRecord lookup, int slot, int reader, int limit)
            {
                int b = lookup.Offset + 4;
                if (!Fits(b, 4))
                    return -1;
                ushort half = ReadLe16(data, b);
                RvInstruction branch = (half & 3) == 3 ?
                    DecodeRv32(ReadLe32(data, b), b) : DecodeRvc(half, b);
                int load = branch.Target ?? -1;
                if (branch.BranchKind != "ne" || branch.Rs1 != 10 || branch.Rs2 != 0 ||
                    load < reader || load + 12 > limit || !Half(load, 0x4108))
                    return -1;
                int convert = load + 2;
                if (SmallConstant(convert, 23) >= 0)
                    convert += 2;
                int store = convert + 4;
                bool correct = slot == 0 ? Half(store, 0xc008) :
                    slot == 1 ? Half(store, 0xc088) : Word(store, 0x00a92023);
                return correct ? Target(convert) : -1;
            }

            // Resolve the three fallback stores only inside a reader called by
            // a paired GPIO interrupt setup. DTB values remain independent.
            private void PulseDefaults()
            {
                foreach (CallRecord setup in calls.Values)
                {
                    int p = setup.Offset, reader = setup.Target;
                    if (reader >= p || !Word(p + 8, 0x00092783) || !Word(p + 32, 0x00094503) ||
                        Target(p + 54) < 0 || Target(p + 94) < 0 || Target(p + 94) != Target(p + 124) ||
                        Target(p + 146) < 0 || Target(p + 146) != Target(p + 168) ||
                        Arg(p + 146, 1) != 1 || Arg(p + 168, 1) != 1)
                        continue;
                    int first = Arg(p + 146, 2), second = Arg(p + 168, 2);
                    if (first == second || first < Xip || second < Xip ||
                        first - Xip >= end - start || second - Xip >= end - start)
                        continue;

                    int limit = Math.Min(p, reader + 1280);
                    string[] keys = { "cf_pin", "cf1_pin", "sel_pin" };
                    var lookups = calls.Values.Where(c => c.Offset >= reader && c.Offset < limit)
                        .Select(c => new { Call = c, Slot = Array.FindIndex(keys, k => Literal(Arg(c.Offset, 2), k)) })
                        .Where(x => x.Slot >= 0).ToList();
                    if (lookups.Count != 3 || lookups.Select(x => x.Slot).Distinct().Count() != 3 ||
                        lookups.Select(x => x.Call.Target).Distinct().Count() != 1)
                        continue;
                    var conversions = lookups.Select(x => MeterStore(x.Call, x.Slot, reader, limit)).Distinct().ToList();
                    if (conversions.Count != 1 || conversions[0] < 0)
                        continue;

                    for (int q = reader; q + 14 <= limit; q += 2)
                    {
                        if (!Half(q + 2, 0xc01c) || !Half(q + 6, 0xc09c) || !Word(q + 10, 0x00f92023))
                            continue;
                        int[] pins = { SmallConstant(q, 15), SmallConstant(q + 4, 15), SmallConstant(q + 8, 15) };
                        if (!pins.All(Pin) || pins.Distinct().Count() != 3)
                            continue;
                        bool match = keys.Select((key, i) => result.Findings
                            .Where(f => f.Kind == Proof.Meter && f.ClaimKey == key)
                            .Select(f => f.Pin).Distinct().SequenceEqual(new[] { pins[i] })).All(x => x);
                        for (int k = 0; k < keys.Length; k++)
                            result.MeterDefaults[keys[k]] = pins[k];
                        result.Notes.Add("BL0937 compiled fallback at 0x" + q.ToString("X") +
                            " uses CF GPIO" + pins[0] + ", CF1 GPIO" + pins[1] + ", SEL GPIO" + pins[2] +
                            (match ? ". All three agree with the device tree." :
                            ". Device tree differs or is incomplete. Do not assume the fallback is active."));
                        return;
                    }
                }
            }

            private bool SerialMeterProbe(int init)
            {
                foreach (CallRecord open in calls.Values)
                {
                    int timer = open.Offset + 28;
                    if (open.Target != init || !Literal(Arg(timer, 0), "cse7759b_uart_timer"))
                        continue;
                    int callback = Address(timer - 24, timer - 16, 14, 14);
                    if (callback < Xip || callback - Xip >= end - start)
                        continue;
                    int begin = start + (callback - Xip);
                    for (int h = begin; h < Math.Min(begin + 768, end); h += 2)
                    {
                        // Header, byte sum over [2,23), and trailing checksum.
                        if (!Word(h, 0x05500713) || !Word(h + 8, 0x0aa00713) ||
                            !Word(h + 36, 0x05a00793) || !Half(h + 44, 0x4709) ||
                            !Half(h + 46, 0x4781) || !Half(h + 48, 0x46dd) ||
                            !Word(h + 50, 0x00ea8633) || !Word(h + 54, 0x00064603) ||
                            !Word(h + 58, 0x97b20705) || !Word(h + 62, 0x0ff7f793) ||
                            !Word(h + 66, 0xfed718e3) || !Word(h + 70, 0x017ac703) ||
                            !Fits(h + 90, 4) || (ReadLe32(data, h + 90) & 0x01fff07f) != 0x00f71063)
                            continue;
                        return true;
                    }
                }
                return false;
            }

            private void MeterUart()
            {
                foreach (CallRecord call in calls.Values)
                {
                    int p = call.Offset, init = call.Target;
                    int tx = Arg(p, 1), rx = Arg(p, 2);
                    if (Arg(p, 0) != 1 || !Pin(tx) || !Pin(rx) || tx % 8 == rx % 8 ||
                        !Half(p - 22, 0x6405) || !Word(p - 20, 0x2c040793) ||
                        !Word(p + 4, 0x2c040593) || !Literal(Arg(p + 34, 0), "/dev/ttyS1"))
                        continue;
                    // UART1 functions 6 and 7 go to the TX and RX signals
                    // respectively. Both pass through the GLB UART selector.
                    int selector = Target(init + 140);
                    if (!Half(init + 4, 0x89ae) || !Half(init + 16, 0x8932) ||
                        !Word(init + 132, 0x4599449d) || !Word(init + 136, 0x0079f513) ||
                        !Word(init + 146, 0x00797513) || Target(init + 150) != selector ||
                        !Word(selector, 0x40000737) || !Word(selector + 4, 0x0c072683) ||
                        !Word(selector + 28, 0x0cf72023) ||
                        !calls.Values.Any(c => c.Target == p - 26 && Literal(Arg(c.Offset + 36, 0), "cse7759b_uart_timer")))
                        continue;
                    string why = "CSE7759B driver at 0x" + p.ToString("X") +
                        " sets UART1 to 4800 baud. Conditional firmware path only, not proof of the installed meter.";
                    if (SerialMeterProbe(p - 26))
                        result.Notes.Add("The UART timer checks 24-byte serial meter frames with an 8-bit checksum. TX/RX cannot be translated into CF, CF1 or SEL assignments.");
                    result.ConditionalMeter = true;
                    Row(tx, "Meter UART1 TX (conditional)", why, Confidence.Medium, Proof.Conditional);
                    Row(rx, "Meter UART1 RX (conditional)", why, Confidence.Medium, Proof.Conditional);
                    result.Notes.Add("UART setup is conditional. It does not identify the installed metering IC or any BL0937 pulse inputs.");
                }
            }

            private void SwitchDefaults()
            {
                foreach (CallRecord read in calls.Values)
                {
                    int p = read.Offset, lookup = read.Target;
                    // A failed configuration lookup selects a block of default
                    // stores. Confirm the field names and offsets at the reader.
                    if (!Fits(p + 4, 32) || !Word(p + 8, 0x0c800793))
                        continue;
                    RvInstruction skip = DecodeRv32(ReadLe32(data, p + 4), p + 4);
                    if (skip.BranchKind != "ge" || skip.Rs1 != 10 || skip.Rs2 != 0 || skip.Target < p + 30)
                        continue;
                    int first = lookup + 28;
                    if (Target(first) < 0 || Target(first + 26) != Target(first) ||
                        Target(first + 130) != Target(first) ||
                        !Literal(Arg(first, 1), "wifi_led") || !Literal(Arg(first + 26, 1), "key0") ||
                        !Literal(Arg(first + 130, 1), "relay0") ||
                        !Word(first + 16, 0x00440613) || !Word(first + 120, 0x01440613))
                        continue;
                    // Resolve constant loads and stores into the settings
                    // structure, including SW from architectural register x0.
                    var regs = new Dictionary<int, int> { [0] = 0, [15] = 200 };
                    var fields = new Dictionary<int, int>();
                    for (int at = p + 12; at < p + 34 && at < skip.Target; )
                    {
                        ushort half = ReadLe16(data, at);
                        bool wide = (half & 3) == 3;
                        RvInstruction op = wide ? DecodeRv32(ReadLe32(data, at), at) : DecodeRvc(half, at);
                        if (op.Kind == "li" && op.Rd > 0 && op.Rd != 8 && op.Imm.HasValue)
                            regs[op.Rd.Value] = op.Imm.Value;
                        else if (op.StoreWidth == 4 && op.Rs1 == 8 && op.Imm.HasValue &&
                            regs.TryGetValue(op.Rs2 ?? -1, out int value))
                            fields[op.Imm.Value] = value;
                        else
                            break;
                        at += wide ? 4 : 2;
                    }
                    if (!fields.TryGetValue(0, out int led) || !fields.TryGetValue(4, out int key) ||
                        !fields.TryGetValue(20, out int relay) || !Pin(led) || !Pin(key) || !Pin(relay) ||
                        led == relay || led == key || relay == key)
                        continue;
                    string why = "Settings fallback at 0x" + (p + 8).ToString("X") +
                        " after failed read. Stored configuration can override these defaults.";
                    Row(led, "Wi-Fi LED (fallback)", why, Confidence.Low);
                    Row(key, "Button (fallback key0)", why + " Verify the button on the board.", Confidence.Low);
                    Row(relay, "Relay (fallback relay0)", why, Confidence.Low);
                    result.Notes.Add("Fallback rows describe compiled defaults only. Confirm the PCB before assigning pins.");
                }
            }
        }

        private static void AnalyzeApplication(
            byte[] data,
            List<DtbHeader> headers,
            List<string> layouts,
            List<string> markers,
            bool deep,
            AnalysisResult result)
        {
            int start;
            int end;
            if (!TryFindFirmwareRegion(data, result.PartitionTables.FirstOrDefault(), out start, out end))
            {
                start = data.Length > 0x12000 ? 0x10000 : 0;
                int firstDtb = headers.Count == 0 ? data.Length : headers.Min(item => item.Base);
                end = deep ? firstDtb : Math.Min(Math.Min(firstDtb, data.Length), 0x90000);
                if (end <= start)
                {
                    start = 0;
                    end = Math.Min(firstDtb, data.Length);
                }
            }
            result.ApplicationScanStart = start;
            result.ApplicationScanEnd = end;

            List<RvInstruction> instructions = DecodeRiscV(data, start, end);
            result.DecodedInstructionCount = instructions.Count;
            List<CallRecord> calls = CollectDirectCalls(instructions);
            List<CallRecord> transfers = CollectDirectTransfers(instructions);
            List<StackPinTuple> stackTuples = FindStackPinTuples(instructions);
            List<DigitalOutputCandidate> digitalOutputs = FindDigitalOutputCandidates(calls);
            AddHardwareGpioFindings(data, start, end, instructions, transfers, result);

            new PeripheralScan(data, start, end, calls, result).Run(layouts, calls, stackTuples);

            foreach (StackPinTuple tuple in stackTuples)
            {
                if (!(markers.Contains("metering framework") || markers.Contains("direct PWM lighting") ||
                      markers.Contains("RGB controller framework") || markers.Contains("SPI lighting") ||
                      markers.Contains("CHT8315 sensor")))
                    continue;
                AddDiagnostic(result, "Application tuple: small integer sequence [" +
                    string.Join(",", tuple.Values) + "] near 0x" +
                    tuple.InstructionOffsets[0].ToString("X", CultureInfo.InvariantCulture) +
                    "; values are not treated as GPIO assignments.");
            }

            foreach (DigitalOutputCandidate candidate in digitalOutputs.Take(8))
            {
                List<string> pairs = candidate.ComplementaryPairs
                    .Where(item => item.Count >= 2)
                    .Take(4)
                    .Select(item => item.First.ToString(CultureInfo.InvariantCulture) + "/" +
                        item.Second.ToString(CultureInfo.InvariantCulture) + " x" +
                        item.Count.ToString(CultureInfo.InvariantCulture))
                    .ToList();
                AddDiagnostic(result, "Application call pattern: target 0x" +
                    candidate.Target.ToString("X", CultureInfo.InvariantCulture) +
                    " receives recurring small first-argument values [" + string.Join(",", candidate.Pins) +
                    "] across " + candidate.CallCount.ToString(CultureInfo.InvariantCulture) + " calls" +
                    (pairs.Count == 0 ? string.Empty : "; nearby opposite-value pairs [" + string.Join(", ", pairs) + "]") +
                    "; callee and argument semantics are unverified.");
            }

            if (markers.Contains("persistent output sort") && !result.Notes.Any(n => n.StartsWith("Compiled RGB fallback", StringComparison.Ordinal)))
                result.Notes.Add("A persistent output-order table (KEY_SORT) exists in the application; its logical colour order could not be resolved from the driver.");
            if (markers.Contains("BP5758D LED driver"))
                result.Notes.Add("The application contains a BP5758D LED-driver implementation; driver data/clock pins require caller-specific analysis before assignment.");
            if (markers.Contains("SPI lighting"))
                result.Notes.Add("The application contains an SPI/addressable-lighting framework; an extracted small pin tuple is not promoted to a data pin without a matched driver call.");
        }

        private static void AddFinding(
            AnalysisResult result,
            int pin,
            string function,
            Confidence confidence,
            string source,
            string evidence,
            bool generic, Proof kind = Proof.Other, string claimKey = null, int supportSite = -1, DtbProperty property = null)
        {
            if (pin < 0 || pin > 22)
            {
                AddDiagnostic(result, "Skipped out-of-range BL602 GPIO" + pin + " from " + source + ".");
                return;
            }
            result.Findings.Add(new Finding
            {
                Pin = pin,
                Function = function ?? "Unknown I/O",
                ConfidenceLevel = confidence,
                BaseConfidence = confidence,
                Kind = kind,
                ClaimKey = claimKey,
                SupportSite = supportSite,
                PropertyOffsets = property == null ? Array.Empty<int>() : new[] { property.ValueOffset },
                Source = source ?? string.Empty,
                Evidence = evidence ?? string.Empty,
                IsGenericClue = generic,
            });
        }

        private static void AddDiagnostic(AnalysisResult result, string text)
        {
            if (!string.IsNullOrWhiteSpace(text))
                result.Diagnostics.Add(text);
        }

        private static void NormalizeDiagnostics(AnalysisResult result)
        {
            List<string> normalized = result.Diagnostics.Distinct(StringComparer.Ordinal).ToList();
            result.Diagnostics.Clear();
            result.Diagnostics.AddRange(normalized);
        }

        private static void NormalizeFindings(AnalysisResult result)
        {
            List<Finding> normalized = new List<Finding>();
            foreach (IGrouping<string, Finding> group in result.Findings.GroupBy(item =>
                item.Pin.ToString(CultureInfo.InvariantCulture) + "|" + item.Function + "|" + item.Source,
                StringComparer.Ordinal))
            {
                Finding best = group.OrderByDescending(item => item.ConfidenceLevel).First();
                string combinedEvidence = string.Join("; ", group.Select(item => item.Evidence)
                    .Where(text => !string.IsNullOrWhiteSpace(text))
                    .Distinct(StringComparer.Ordinal));
                normalized.Add(new Finding
                {
                    Pin = best.Pin,
                    Function = best.Function,
                    ConfidenceLevel = best.ConfidenceLevel,
                    BaseConfidence = best.BaseConfidence,
                    Kind = best.Kind,
                    ClaimKey = best.ClaimKey,
                    SupportSite = group.Max(f => f.SupportSite),
                    PropertyOffsets = group.SelectMany(f => f.PropertyOffsets).Distinct().ToArray(),
                    Source = best.Source,
                    Evidence = combinedEvidence,
                    IsGenericClue = group.All(item => item.IsGenericClue),
                });
            }
            result.Findings.Clear();
            result.Findings.AddRange(normalized);
        }

        // The base level belongs to the extractor that made the claim.
        // Combine independent observations once, after deduplication. Never
        // use a boosted level, display text or a diagnostic as another vote.
        private static void ScoreFindings(AnalysisResult result)
        {
            var ambiguous = new HashSet<Finding>(result.Findings
                .Where(f => f.ClaimKey != null && !f.IsGenericClue)
                .GroupBy(f => f.ClaimKey, StringComparer.Ordinal)
                .Where(g => g.Select(f => f.Pin).Distinct().Count() > 1)
                .SelectMany(g => g));

            foreach (var group in result.Findings.GroupBy(f => f.Pin))
            {
                var rows = group.Where(f => !f.IsGenericClue).ToList();
                bool setup = rows.Any(f => f.Kind == Proof.OutputConfig);
                bool table = rows.Any(f => f.Kind == Proof.ChannelOutput || f.Kind == Proof.Secondary);
                bool factory = result.FactoryPins.Contains(group.Key);
                int state = rows.Where(f => f.Kind == Proof.Write).Select(f => f.SupportSite).DefaultIfEmpty(-1).Max();
                var roles = rows.Where(f => f.Kind != Proof.Write && f.Kind != Proof.OutputConfig &&
                    f.Kind != Proof.InputConfig && f.BaseConfidence >= Confidence.High).ToList();
                bool competing = roles.Count > 1;
                bool input = rows.Any(f => f.Kind == Proof.InputConfig);
                if (competing || (input && (setup || table || rows.Any(f => f.Kind == Proof.NamedOutput))))
                {
                    result.MixedUsePins.Add(group.Key);
                    result.Notes.Add("GPIO" + group.Key + " has multiple roles or directions. Check for mode switching before use.");
                }

                foreach (Finding f in rows)
                {
                    if (ambiguous.Contains(f) && f.BaseConfidence >= Confidence.Medium)
                    {
                        f.ConflictingDeclaration = true;
                        SetConfidence(f, Confidence.Medium, "Different pins are declared for this role. Check which configuration is active.");
                        continue;
                    }
                    if (competing || factory)
                        continue;
                    if (f.Kind == Proof.Write && f.BaseConfidence == Confidence.Medium && (setup || table))
                    {
                        SetConfidence(f, Confidence.High, (setup ? "Separate GPIO output setup" : "Independent channel-table output setup") +
                            " agrees with the write. This supports output use only.");
                    }
                    else if (f.Kind == Proof.Meter && result.MeterDefaults.TryGetValue(f.ClaimKey, out int fallback))
                    {
                        if (fallback == f.Pin)
                            SetConfidence(f, Confidence.VeryHigh, "The compiled meter default and device tree agree for this signal.");
                        else
                            f.ConfidenceReason = "Compiled default GPIO" + fallback + " differs. The named DTB assignment stands alone.";
                    }
                    else if (!input && state >= 0 && (f.Kind == Proof.ChannelOutput || (f.Kind == Proof.NamedOutput && setup)))
                    {
                        SetConfidence(f, Confidence.VeryHigh, "Separate on/off state writer at 0x" + state.ToString("X") +
                            " drives this configured output and saves the state.");
                    }
                    else if (!input && setup && f.Kind == Proof.DirectPwm && f.SupportSite >= 0)
                    {
                        SetConfidence(f, Confidence.VeryHigh, "GPIO output setup and the separate PWM duty sequence at 0x" +
                            f.SupportSite.ToString("X") + " agree with the initialisation order.");
                    }
                }
            }
        }

        // Classify by producer and claim. A precise observation of a GPIO
        // write, log port or fallback is not a product assignment.
        private static void ClassifyFindings(AnalysisResult result)
        {
            foreach (var group in result.Findings.GroupBy(f => f.Pin))
            {
                bool conflict = group.Count(f => f.ClaimKey != null && f.Kind != Proof.Log) > 1;
                foreach (Finding f in group)
                {
                    if (f.IsGenericClue || f.Kind == Proof.Read || f.Kind == Proof.Write ||
                        f.Kind == Proof.InputConfig || f.Kind == Proof.OutputConfig ||
                        f.Kind == Proof.Log || f.Kind == Proof.Conditional || f.BaseConfidence == Confidence.Low)
                    {
                        f.Category = EvidenceClass.Diagnostic;
                        continue;
                    }
                    bool functional = f.Kind == Proof.ChannelOutput || f.Kind == Proof.TableInput ||
                        f.Kind == Proof.DirectPwm || f.Kind == Proof.Driver ||
                        ((f.Kind == Proof.NamedOutput || f.Kind == Proof.Meter) && f.ConfidenceLevel == Confidence.VeryHigh);
                    f.Category = functional && f.ConfidenceLevel >= Confidence.High &&
                        !conflict && !result.FactoryPins.Contains(group.Key) ? EvidenceClass.Likely : EvidenceClass.Configured;
                    if (f.Category == EvidenceClass.Configured && f.ConfidenceLevel == Confidence.High &&
                        f.ClaimKey != null && f.Kind != Proof.Meter)
                        SetConfidence(f, Confidence.Medium, "DTB declaration only. Active use has not been established.");
                }
            }
        }

        private static void SetConfidence(Finding f, Confidence level, string reason)
        {
            f.ConfidenceLevel = level;
            f.ConfidenceReason = reason;
        }

        private static int IndexOf(byte[] haystack, byte[] needle, int start, int endExclusive)
        {
            if (needle == null || needle.Length == 0)
                return start;
            int final = Math.Min(endExclusive, haystack.Length) - needle.Length;
            for (int index = Math.Max(0, start); index <= final; index++)
            {
                bool equal = true;
                for (int offset = 0; offset < needle.Length; offset++)
                {
                    if (haystack[index + offset] != needle[offset])
                    {
                        equal = false;
                        break;
                    }
                }
                if (equal)
                    return index;
            }
            return -1;
        }
    }
}
