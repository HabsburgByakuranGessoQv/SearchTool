using System.Collections.ObjectModel;
using System.Globalization;
using System.Text;

namespace Search.Application;

internal sealed record LegacyCriteriaUnconvertedField(string Path, LegacyCriteriaValueKind Kind);

// Diagnostic only: every field remains unconverted, including numeric zero and
// apparently familiar names. Never include field values, XML, scripts or paths
// stored in the document. No input can become an executable migration action.
internal sealed record LegacyCriteriaInspection(int Sections, int Fields, int NumberFields, int TextFields,
    int ObjectFields, int OpaqueFields, ReadOnlyCollection<LegacyCriteriaUnconvertedField> Examples)
{
    private const int ExamplesPerKind = 3;

    internal static LegacyCriteriaInspection Read(LegacyCriteriaDocument document, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(document);
        var sections = 0; var fields = 0;
        var counts = new int[4];
        var samples = Enumerable.Range(0, 4).Select(_ => new List<LegacyCriteriaUnconvertedField>()).ToArray();
        Visit(document, "", 0);
        // Surface opaque/binary boundaries before readable but unverified fields.
        var examples = new[] { LegacyCriteriaValueKind.Opaque, LegacyCriteriaValueKind.Number,
            LegacyCriteriaValueKind.Text, LegacyCriteriaValueKind.Object }
            .SelectMany(kind => samples[(int)kind]).ToArray();
        return new(sections, fields, counts[0], counts[1], counts[2], counts[3], Array.AsReadOnly(examples));

        void Visit(LegacyCriteriaDocument current, string parent, int depth)
        {
            token.ThrowIfCancellationRequested();
            if (depth > LegacyCriteriaDocument.MaximumObjectDepth) throw new ArgumentException("旧条件诊断层级过深。");
            foreach (var section in current.Sections)
            {
                if (++sections > LegacyCriteriaDocument.MaximumSections) throw new ArgumentException("旧条件诊断分节过多。");
                var sectionPath = parent + "/" + Segment(section.Name);
                foreach (var field in section.Fields)
                {
                    token.ThrowIfCancellationRequested();
                    if (++fields > LegacyCriteriaDocument.MaximumFields || !Enum.IsDefined(field.Kind))
                        throw new ArgumentException("旧条件诊断字段无法确认。");
                    var path = sectionPath + "/" + Segment(field.Name);
                    var kind = (int)field.Kind;
                    counts[kind]++;
                    if (samples[kind].Count < ExamplesPerKind) samples[kind].Add(new(path, field.Kind));
                    if (field.Object is { } nested) Visit(nested, path, depth + 1);
                }
            }
        }
    }

    internal string RefusalMessage()
    {
        var message = new StringBuilder("已识别原软件 SRF 条件文件；结构读取不等于兼容，未载入或替换当前条件。\n")
            .Append("共").Append(Sections).Append("节、").Append(Fields).Append("字段：数值").Append(NumberFields)
            .Append("，文字").Append(TextFields).Append("，嵌套对象").Append(ObjectFields).Append("，未知/二进制")
            .Append(OpaqueFields).Append("。所有字段仍待语义核对，未忽略任何字段。\n未转换位置示例（不含字段内容）：");
        foreach (var item in Examples)
        {
            var safe = DisplayPath(item.Path);
            message.Append('\n').Append(safe).Append("：").Append(item.Kind switch
            {
                LegacyCriteriaValueKind.Opaque => "未知或二进制表示，未反序列化",
                LegacyCriteriaValueKind.Number => "数值语义未确认，0不视作停用",
                LegacyCriteriaValueKind.Text => "文字语义及表达式模式未确认",
                _ => "嵌套配置未转换，未执行其内容"
            });
        }
        if (Fields > Examples.Count) message.Append("\n其余").Append(Fields - Examples.Count).Append("字段亦未转换。");
        return message.ToString();
    }

    private static string Segment(string value) => value.Replace("~", "~0", StringComparison.Ordinal).Replace("/", "~1", StringComparison.Ordinal);

    private static string DisplayPath(string path)
    {
        // Escape non-ASCII names, including bidi/format controls, in UI diagnostics.
        var safe = new StringBuilder();
        foreach (var character in path)
            if (character is >= ' ' and <= '~') safe.Append(character);
            else safe.Append("\\u").Append(((int)character).ToString("x4", CultureInfo.InvariantCulture));
        return safe.Length <= 160 ? safe.ToString() : safe.ToString(0, 70) + "…" + safe.ToString(safe.Length - 70, 70);
    }
}
