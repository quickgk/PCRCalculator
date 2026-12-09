using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using Elements.Battle;
using ExcelDataReader;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using OfficeOpenXml;
using PCRCaculator;
using PCRCaculator.Guild;

namespace ExcelHelper
{
    public static partial class ExcelHelper
    {
        private const string StrictSwitchSheetName = "开关轴";
        private const string StrictSwitchMetricsSheetName = "复核计量";
        private const string StrictSwitchMetadataSheetName = "开关轴元数据";
        private const string StrictSwitchWorkbookMarker = "PCRCalculator.StrictSwitchWorkbook";
        private const string StrictSwitchMetadataMarker = StrictSwitchWorkbookMarker + ".Metadata";
        private const int StrictSwitchMetadataChunkSize = 16_384;
        private static readonly string[] StrictSwitchColumns =
        {
            "槽位（6=主Boss）", "角色 / 主Boss", "绑定 ID", "第几次UB", "SET1", "SET2", "SET3", "SET4", "SET5", "AUTO"
        };
        private static readonly (string Name, JTokenType Type)[] StrictSwitchMetadataFields =
        {
            (nameof(GuildStrictSwitchArtifact.Version), JTokenType.Integer),
            (nameof(GuildStrictSwitchArtifact.ContextKey), JTokenType.String),
            (nameof(GuildStrictSwitchArtifact.ContextVersion), JTokenType.String),
            (nameof(GuildStrictSwitchArtifact.Offline), JTokenType.Boolean),
            (nameof(GuildStrictSwitchArtifact.Skipping), JTokenType.Boolean),
            (nameof(GuildStrictSwitchArtifact.Target), JTokenType.Integer),
            (nameof(GuildStrictSwitchArtifact.TpDemand), JTokenType.Integer),
            (nameof(GuildStrictSwitchArtifact.Seeds), JTokenType.Array),
            (nameof(StrictSwitchInput.Binding), JTokenType.Array),
            (nameof(GuildStrictSwitchArtifact.Proofs), JTokenType.Array)
        };

        internal static byte[] WriteStrictSwitchWorkbook(GuildStrictSwitchArtifact artifact)
        {
            if (artifact == null) throw new ArgumentNullException(nameof(artifact));
            artifact.Validate();
            using (var package = new ExcelPackage())
            {
                var axis = package.Workbook.Worksheets.Add(StrictSwitchSheetName);
                axis.Cells[1, 1, 1, StrictSwitchColumns.Length].Merge = true;
                axis.Cells[1, 1].Value = StrictSwitchWorkbookMarker;
                for (int col = 0; col < StrictSwitchColumns.Length; col++)
                {
                    axis.Cells[2, col + 1].Value = StrictSwitchColumns[col];
                    axis.Column(col + 1).Width = col < 2 ? 24 : col < 4 ? 13 : 9;
                }
                axis.Cells[1, 1, 2, StrictSwitchColumns.Length].Style.Font.Bold = true;
                axis.View.FreezePanes(3, 1);

                // These are occurrence-keyed rules, not a single seed's timeline or a list of changed bits.
                int row = 3;
                foreach (var item in artifact.Input.SwitchMap.OrderBy(item => item.Key))
                {
                    bool opening = item.Key == 0;
                    int slot = opening ? 0 : (item.Key - 1) % 6 + 1;
                    int id = opening ? 0 : artifact.Input.Binding[slot - 1];
                    axis.Cells[row, 1].Value = opening ? (object)"开局" : slot;
                    axis.Cells[row, 2].Value = StrictSwitchActorName(slot, id);
                    axis.Cells[row, 3].Value = id;
                    axis.Cells[row, 4].Value = opening ? 0 : (item.Key - 1) / 6 + 1;
                    for (int bit = 0; bit < 6; bit++)
                        axis.Cells[row, bit + 5].Value = (item.Value & (1 << bit)) != 0 ? "开" : "关";
                    row++;
                }

                WriteStrictSwitchMetrics(package.Workbook, artifact);

                // Only the visible body serializes the switch map. Metadata cannot restore a missing body row.
                var metadata = new
                {
                    artifact.Version, artifact.ContextKey, artifact.ContextVersion, artifact.Offline, artifact.Skipping,
                    artifact.Target, artifact.TpDemand, artifact.Seeds, artifact.Input.Binding, artifact.Proofs
                };
                string json = JsonConvert.SerializeObject(metadata, Formatting.None, new JsonSerializerSettings
                {
                    StringEscapeHandling = StringEscapeHandling.EscapeNonAscii
                });
                var meta = package.Workbook.Worksheets.Add(StrictSwitchMetadataSheetName);
                meta.Hidden = eWorkSheetHidden.Hidden;
                meta.Cells[1, 1].Value = StrictSwitchMetadataMarker;
                int chunks = (json.Length - 1) / StrictSwitchMetadataChunkSize + 1;
                meta.Cells[1, 2].Value = chunks;
                for (int index = 0; index < chunks; index++)
                {
                    int start = index * StrictSwitchMetadataChunkSize;
                    meta.Cells[index + 2, 1].Value = index + 1;
                    meta.Cells[index + 2, 2].Value = json.Substring(start, Math.Min(StrictSwitchMetadataChunkSize, json.Length - start));
                }
                return package.GetAsByteArray();
            }
        }

        private static void WriteStrictSwitchMetrics(ExcelWorkbook workbook, GuildStrictSwitchArtifact artifact)
        {
            // Replay verifies these per-seed anchors and the policy state applied at each one.
            // This sheet is not read back and cannot supply proof or restore missing body data.
            var anchorsBySeed = artifact.Proofs.Select(proof => (IReadOnlyList<int>)proof.Anchors).ToArray();
            var metrics = GuildSwitchMetrics.Measure(anchorsBySeed, artifact.Input);
            var sheet = workbook.Worksheets.Add(StrictSwitchMetricsSheetName);
            sheet.Cells[1, 1, 1, 4].Merge = true;
            sheet.Cells[1, 1].Value = "复核计量（仅展示，不参与导入）";
            sheet.Cells[2, 1].Value = "总操作行";
            sheet.Cells[2, 2].Value = metrics.OperationRows;
            sheet.Cells[2, 3, 2, 4].Merge = true;
            sheet.Cells[2, 3].Value = "开局 1 行 + 各种子实际切换锚点的并集";
            sheet.Cells[3, 1].Value = "展示正文行";
            sheet.Cells[3, 2].Value = artifact.Input.SwitchMap.Count;
            sheet.Cells[3, 3, 3, 4].Merge = true;
            sheet.Cells[3, 3].Value = "开局及所有映射键，含未切换的行";
            sheet.Cells[4, 1, 4, 4].Merge = true;
            sheet.Cells[4, 1].Value = "以下各场的切换次数和拨键数不计开局。";

            const int header = 6;
            sheet.Cells[header, 1].Value = "固定种子";
            sheet.Cells[header, 2].Value = "切换次数";
            sheet.Cells[header, 3].Value = "拨键数";
            sheet.Cells[header, 4].Value = "原始伤害（精确值）";
            sheet.Cells[1, 1].Style.Font.Bold = true;
            sheet.Cells[header, 1, header, 4].Style.Font.Bold = true;
            sheet.Column(1).Width = 16;
            sheet.Column(2).Width = 14;
            sheet.Column(3).Width = 16;
            sheet.Column(4).Width = 28;
            for (int i = 0; i < artifact.Proofs.Length; i++)
            {
                int row = header + 1 + i;
                sheet.Cells[row, 1].Value = artifact.Seeds[i];
                sheet.Cells[row, 2].Value = metrics.ChangesBySeed[i];
                sheet.Cells[row, 3].Value = metrics.PressesBySeed[i];
                // Excel numeric cells round beyond 15 significant digits. Keep the exact Int64 as text.
                sheet.Cells[row, 4].Style.Numberformat.Format = "@";
                sheet.Cells[row, 4].Value = artifact.Proofs[i].Damage.ToString(CultureInfo.InvariantCulture);
            }
        }

        private static string StrictSwitchActorName(int slot, int id)
        {
            if (slot == 0) return "全队";
            if (slot == 6) return "主Boss";
            var names = MainManager.Instance?.UnitName_cn;
            return names != null && names.TryGetValue(id, out var name) && !string.IsNullOrWhiteSpace(name) ? name : "角色";
        }

        internal static GuildStrictSwitchArtifact ReadStrictSwitchWorkbook(byte[] bytes)
        {
            if (bytes == null) throw new ArgumentNullException(nameof(bytes));
            using (var stream = new MemoryStream(bytes, writable: false))
            using (var reader = ExcelReaderFactory.CreateReader(stream))
                return ReadStrictSwitchWorkbook(reader, out _) ?? throw new InvalidDataException("缺少开关轴标记。");
        }

        // One pass works even when the metadata or legacy save sheet is before the visible switch sheet.
        private static GuildStrictSwitchArtifact ReadStrictSwitchWorkbook(IExcelDataReader reader, out string legacyData)
        {
            legacyData = null;
            Dictionary<int, (int Id, byte State)> body = null;
            string metadata = null;
            InvalidDataException metadataError = null;
            do
            {
                if (reader.Name == StrictSwitchSheetName && reader.Read() &&
                    Equals(StrictSwitchCell(reader, 0), StrictSwitchWorkbookMarker))
                {
                    if (body != null) throw new InvalidDataException("存在重复的开关轴页。");
                    body = ReadStrictSwitchBody(reader);
                }
                else if (reader.Name == StrictSwitchMetadataSheetName)
                {
                    try
                    {
                        if (metadata != null || metadataError != null) throw new InvalidDataException("存在重复的开关轴元数据页。");
                        metadata = ReadStrictSwitchMetadata(reader);
                    }
                    catch (InvalidDataException error) { metadataError = error; }
                }
                else if (reader.Name == "savePage" && body == null && legacyData == null && reader.Read() && reader.Read())
                    legacyData = StrictSwitchCell(reader, 0) as string;
            } while (reader.NextResult());

            if (body == null) return null;
            if (metadataError != null) throw metadataError;
            if (metadata == null) throw new InvalidDataException("缺少开关轴元数据页。");

            GuildStrictSwitchArtifact artifact;
            int[] binding;
            try
            {
                using (var json = new JsonTextReader(new StringReader(metadata)) { DateParseHandling = DateParseHandling.None })
                {
                    var fields = JObject.Load(json, new JsonLoadSettings { DuplicatePropertyNameHandling = DuplicatePropertyNameHandling.Error });
                    if (json.Read() || fields.Count != StrictSwitchMetadataFields.Length ||
                        StrictSwitchMetadataFields.Any(field => fields[field.Name]?.Type != field.Type))
                        throw new InvalidDataException("开关轴元数据字段不完整或包含不允许的内容。");
                    var serializer = JsonSerializer.Create(new JsonSerializerSettings
                    {
                        ConstructorHandling = ConstructorHandling.AllowNonPublicDefaultConstructor
                    });
                    artifact = fields.ToObject<GuildStrictSwitchArtifact>(serializer);
                    binding = fields[nameof(StrictSwitchInput.Binding)].ToObject<int[]>(serializer);
                }
            }
            catch (JsonException error)
            {
                throw new InvalidDataException("开关轴元数据无法解析。", error);
            }

            if (binding?.Length != 6) throw new InvalidDataException("开关轴缺少稳定槽位绑定。");
            var switches = new Dictionary<int, byte>(body.Count);
            foreach (var row in body)
            {
                int expectedId = row.Key == 0 ? 0 : binding[(row.Key - 1) % 6];
                if (row.Value.Id != expectedId)
                    throw new InvalidDataException($"开关轴锚点 {row.Key} 的可见绑定 ID 与元数据不符。");
                switches.Add(row.Key, row.Value.State);
            }
            artifact.Input = new StrictSwitchInput { Binding = binding, SwitchMap = switches };
            artifact.Validate();
            return artifact;
        }

        private static Dictionary<int, (int Id, byte State)> ReadStrictSwitchBody(IExcelDataReader reader)
        {
            if (string.Equals(reader.VisibleState, "hidden", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(reader.VisibleState, "veryHidden", StringComparison.OrdinalIgnoreCase) || reader.RowHeight == 0)
                throw new InvalidDataException("开关轴及标记须可见。");
            if (!reader.Read() || reader.RowHeight == 0 || reader.FieldCount < StrictSwitchColumns.Length ||
                StrictSwitchColumns.Where((title, col) => !Equals(StrictSwitchCell(reader, col), title)).Any())
                throw new InvalidDataException("开关轴正文表头不符。");
            if (Enumerable.Range(0, StrictSwitchColumns.Length).Any(col => reader.GetColumnWidth(col) == 0))
                throw new InvalidDataException("开关轴的正文列须全部可见。");

            var body = new Dictionary<int, (int Id, byte State)>();
            while (reader.Read())
            {
                if (!Enumerable.Range(0, reader.FieldCount).Any(col => StrictSwitchCell(reader, col) != null)) continue;
                int row = reader.Depth + 1;
                object slotCell = StrictSwitchCell(reader, 0);
                bool opening = Equals(slotCell, "开局");
                try
                {
                    if (reader.RowHeight == 0 ||
                        Enumerable.Range(StrictSwitchColumns.Length, Math.Max(0, reader.FieldCount - StrictSwitchColumns.Length))
                            .Any(col => StrictSwitchCell(reader, col) != null) ||
                        string.IsNullOrWhiteSpace(StrictSwitchCell(reader, 1) as string) ||
                        !TryReadStrictSwitchInteger(StrictSwitchCell(reader, 2), out int id) ||
                        !TryReadStrictSwitchInteger(StrictSwitchCell(reader, 3), out int count))
                        throw new InvalidDataException("正文必须可见并明确填写槽位、角色、绑定 ID 和 UB 次数。");
                    int key = 0;
                    if (opening)
                    {
                        if (id != 0 || count != 0) throw new InvalidDataException("开局行的绑定 ID 和 UB 次数必须为 0。");
                    }
                    else
                    {
                        if (!TryReadStrictSwitchInteger(slotCell, out int slot) || slot < 1 || slot > 6 || count < 1 || id < 1)
                            throw new InvalidDataException("槽位须为 1–6，绑定 ID 和 UB 次数须为正整数。");
                        key = checked(6 * (count - 1) + slot);
                    }
                    byte state = 0;
                    for (int bit = 0; bit < 6; bit++)
                    {
                        object cell = StrictSwitchCell(reader, bit + 4);
                        if (Equals(cell, "开")) state |= (byte)(1 << bit);
                        else if (!Equals(cell, "关")) throw new InvalidDataException("每个 SET 和 AUTO 都必须填写“开”或“关”。");
                    }
                    if (!body.TryAdd(key, (id, state))) throw new InvalidDataException("出现重复的开局或 UB 锚点。");
                }
                catch (Exception error) when (error is InvalidDataException || error is OverflowException)
                {
                    throw new InvalidDataException($"开关轴第 {row} 行：{error.Message}", error);
                }
            }
            return body;
        }

        private static string ReadStrictSwitchMetadata(IExcelDataReader reader)
        {
            if (!reader.Read() || !Equals(StrictSwitchCell(reader, 0), StrictSwitchMetadataMarker) ||
                !TryReadStrictSwitchInteger(StrictSwitchCell(reader, 1), out int chunks) || chunks < 1 || chunks > reader.RowCount - 1)
                throw new InvalidDataException("开关轴元数据页表头或分块数无效。");
            var text = new StringBuilder();
            for (int index = 1; index <= chunks; index++)
            {
                if (!reader.Read() || !TryReadStrictSwitchInteger(StrictSwitchCell(reader, 0), out int actual) || actual != index ||
                    !(StrictSwitchCell(reader, 1) is string part) || part.Length == 0 || part.Length > StrictSwitchMetadataChunkSize)
                    throw new InvalidDataException($"开关轴元数据缺少或乱序分块 {index}。");
                text.Append(part);
            }
            while (reader.Read())
                if (StrictSwitchCell(reader, 0) != null || StrictSwitchCell(reader, 1) != null)
                    throw new InvalidDataException("开关轴元数据存在未声明的分块。");
            return text.ToString();
        }

        private static object StrictSwitchCell(IExcelDataReader reader, int column) =>
            column < reader.FieldCount ? reader.GetValue(column) : null;

        private static bool TryReadStrictSwitchInteger(object cell, out int value)
        {
            if (cell is int integer) { value = integer; return true; }
            if (cell is double number && number >= int.MinValue && number <= int.MaxValue && number == Math.Truncate(number))
            {
                value = (int)number;
                return true;
            }
            return int.TryParse(cell as string, NumberStyles.None, CultureInfo.InvariantCulture, out value);
        }
    }
}
