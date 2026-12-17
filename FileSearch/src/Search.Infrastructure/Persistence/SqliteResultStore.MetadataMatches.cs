using System.Text.Json;
using Microsoft.Data.Sqlite;
using Search.Contracts;

namespace Search.Infrastructure.Persistence;

public sealed partial class SqliteResultStore
{
    private static MetadataMatchEvidence? ReadMetadataMatches(SqliteDataReader reader,int ordinal)
    {
        if(reader.IsDBNull(ordinal))return null;
        try
        {
            return JsonSerializer.Deserialize<MetadataMatchEvidence>(reader.GetString(ordinal),Protocol.Json)
                ?? throw new InvalidDataException("文件名或所在位置的匹配依据为空，原数据已保留。");
        }
        catch(JsonException error){throw new InvalidDataException("文件名或所在位置的匹配依据无效，原数据已保留。",error);}
    }

    private static MetadataMatchEvidence? CopyMetadataMatches(ResultItem item,ScanRequest? request=null)
    {
        if(item.MetadataMatches is not { } metadata)return null;
        var copied=MetadataMatchContract.Copy(metadata,item,request);
        if(item.Locations is null || item.Locations.Any(hit=>hit is null || hit.Word is null ||
            hit.RuleIds is null || hit.RuleIds.Any(id=>id is null)) || item.RuleResults is null ||
            item.RuleResults.Any(rule=>rule is null || !Enum.IsDefined(rule.Match) || rule.MatchCount<0))
            throw new ArgumentException("匹配依据不完整。");
        long characters=0;
        foreach(var hit in item.Locations)characters+=hit.Word.Length+hit.RuleIds.Sum(id=>(long)id.Length);
        foreach(var hit in copied.Locations)characters+=hit.Word.Length+hit.RuleIds.Sum(id=>(long)id.Length);
        if(characters>32768)throw new ArgumentException("正文、文件名和所在位置的匹配依据超过限制。");
        return copied;
    }

    private static void ValidateMetadataRequests(SqliteConnection source,List<ResultItem> rows,CancellationToken token)
    {
        // Legacy pages do not need another query. A page containing metadata evidence shares its frozen request lookup.
        var requests=new Dictionary<string,ScanRequest>(StringComparer.Ordinal);
        foreach(var row in rows.Where(row=>row.MetadataMatches is not null))
        {
            token.ThrowIfCancellationRequested();
            if(!requests.TryGetValue(row.JobId,out var request))
            {
                using var command=source.CreateCommand();command.CommandText="SELECT Request FROM Job WHERE Id=$job";
                command.Parameters.AddWithValue("$job",row.JobId);
                var json=command.ExecuteScalar() as string ?? throw new InvalidDataException("匹配依据所属任务不存在，原数据已保留。");
                try { request=JsonSerializer.Deserialize<ScanRequest>(json,Protocol.Json) ?? throw new JsonException("Null task conditions."); }
                catch(JsonException error){throw new InvalidDataException("匹配依据所属任务条件无效，原数据已保留。",error);}
                requests.Add(row.JobId,request);
            }
            try { _=CopyMetadataMatches(row,request); }
            catch(ArgumentException error){throw new InvalidDataException("匹配依据与扫描时的条件不一致，原数据已保留。",error);}
        }
    }

    private static MetadataMatchEvidence? CloneMetadataMatches(MetadataMatchEvidence? value)=>value is null?null:
        value with{Locations=value.Locations.Select(hit=>hit with{RuleIds=hit.RuleIds.ToArray()}).ToArray()};
}
