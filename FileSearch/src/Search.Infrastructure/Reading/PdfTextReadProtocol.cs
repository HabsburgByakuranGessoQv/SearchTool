using System.Text.Json;
using System.Text.RegularExpressions;

namespace Search.Infrastructure.Reading;

internal static class PdfTextReadProtocol
{
    private static readonly Regex Page = new(@"\A第 [1-9][0-9]{0,8} 页\z", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly Regex Annotation = new(@"\A第 ([1-9][0-9]{0,3}|10000) 页，批注 ([1-9][0-9]{0,3}|10000) / (正文|作者|主题)\z", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly Regex Form = new(@"\APDF表单 ([1-9][0-9]{0,3}|10000) / 保存值 ([1-9][0-9]?|1[0-9]{2}|2[0-4][0-9]|25[0-6])\z", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    internal static string? Describe(JsonElement root, string extension)
    {
        var scope = root.TryGetProperty("scope", out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        var forms = scope == "nativePdfPages+reviewText+formValues";
        var reviews = forms || scope == "nativePdfPages+reviewText";
        var declared = reviews || scope == "nativePdfPages";
        var hasUncertain = root.TryGetProperty("uncertainPdfAnnotations", out var uncertain);
        var hasUncertainForms = root.TryGetProperty("uncertainPdfForms", out var uncertainForms);
        if (!extension.Equals(".pdf", StringComparison.OrdinalIgnoreCase))
        { if (declared || hasUncertain || hasUncertainForms) throw new InvalidDataException("PDF文字范围来源无效。"); return null; }
        if (!declared || hasUncertain && (!reviews || uncertain.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) ||
            hasUncertainForms && (!forms || uncertainForms.ValueKind is not (JsonValueKind.True or JsonValueKind.False)))
            throw new InvalidDataException("PDF文字读取范围无法确认。");
        if (reviews)
            foreach (var block in root.GetProperty("blocks").EnumerateArray())
            {
                if (!block.TryGetProperty("kind", out var kind) || kind.ValueKind != JsonValueKind.String ||
                    !block.TryGetProperty("location", out var location) || location.ValueKind != JsonValueKind.String ||
                    location.GetString() is not { Length: <= 100 } label ||
                    !(kind.GetString() == "nativeText" ? Page.IsMatch(label) : kind.GetString() == "pdfAnnotation" ? Annotation.IsMatch(label) :
                        forms && kind.GetString() == "pdfFormValue" && Form.IsMatch(label)))
                    throw new InvalidDataException("PDF文字字段来源或位置无效。");
            }
        return (forms
            ? "已读取PDF原生页面文字、常见批注及可确认的AcroForm文本/选择框保存值；表单位置是字段遍历序号，不是页码；扫描图像、OCR、密码字段、XFA、默认值、外观、附件及动作未检查或执行"
            : reviews
            ? "已读取PDF原生页面文字及可确认的常见批注保存正文、作者和主题；扫描图像、OCR、表单、富文本外观、附件及动作未检查或执行"
            : "已读取PDF原生页面文字；批注、扫描图像、OCR、表单及嵌入资源尚未检查") +
            (hasUncertain && uncertain.GetBoolean() ? "；部分批注类型、身份或字段无法确认，未采用未知内容" : "") +
            (hasUncertainForms && uncertainForms.GetBoolean() ? "；部分表单结构、字段类型或保存值未采用" : "") +
            (root.TryGetProperty("status", out var status) && status.GetString() == "partial" ? "；文字超过本次读取限额" : "");
    }
}
