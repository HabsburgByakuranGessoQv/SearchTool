using System.Security.Cryptography;
using Search.Contracts;

namespace Search.Application;

public sealed partial class JobCoordinator
{
    private sealed record ArchiveHashResult(ArchiveMemberReference Member, FileHashValue[] Values);

    private async Task<ResultItem[]> ReadArchiveHashesAsync(Run run, IArchiveContentReader archives,
        IReadOnlyList<ArchiveMemberReference> members, CancellationToken token)
    {
        var algorithms = run.HashAlgorithms.Append(FileHashAlgorithm.Sha256).Distinct().ToArray();
        const long archiveLimit = 4L * 1024 * 1024 * 1024;
        const long memberLimit = 1024L * 1024 * 1024;
        var expected = members.ToHashSet();
        var outcomes = await archives.ReadArchiveMembersAsync(members, archiveLimit, memberLimit, memberLimit,
            async (member, input, cancellation) =>
            {
                if (!expected.Contains(member)) throw new InvalidDataException("压缩包成员校验来源无法确认。");
                return new ArchiveHashResult(member, await ComputeInternalFileHashesAsync(input, member.UncompressedSize, algorithms, cancellation).ConfigureAwait(false));
            }, token).ConfigureAwait(false);
        if (outcomes is null || outcomes.Length != members.Count || members.Distinct().Count() != members.Count)
            throw new InvalidDataException("压缩包成员校验结果不完整。");
        var results = new Dictionary<ArchiveMemberReference, ArchiveMemberOutcome<ArchiveHashResult>>();
        foreach (var outcome in outcomes)
            if (outcome is null || outcome.Member is null || !expected.Contains(outcome.Member) ||
                !results.TryAdd(outcome.Member, outcome) || outcome.Failure is { } failure && !Enum.IsDefined(failure) ||
                outcome.Failure is not null && outcome.Value is not null)
                throw new InvalidDataException("压缩包成员校验结果无法确认。");
        return members.Select(member =>
        {
            var outcome = results[member];
            var resource = new DiscoveredResource(member.ContainerPath, member.UncompressedSize, default);
            var eligible = run.Names.MatchArchiveMember(member, token);
            if (outcome.Failure is { } failure)
                return BindMember(HashUnknown(run, resource, eligible, ReadCoverage.Unreadable, ArchiveMemberFailureReason(failure)), member);
            var boundResult = outcome.Value ?? throw new InvalidDataException("压缩包成员校验结果为空。");
            RequireArchiveMember(member, boundResult.Member);
            var values = FileHashContract.CopyValues(boundResult.Values);
            if (values.Length != algorithms.Length || algorithms.Any(algorithm => values.All(value => value.Algorithm != algorithm)))
                throw new InvalidDataException("压缩包成员校验结果不完整。");
            var matches = run.HashRules.Select((rule, index) => (eligible & (1UL << index)) != 0 &&
                (rule is null || values.Any(value => rule.Algorithms.Contains(value.Algorithm) && rule.Values.Contains(value.Value)))).ToArray();
            var matched = run.Info.Request.RuleRelation == RuleRelation.All ? matches.All(value => value) : matches.Any(value => value);
            return BindMember(new ResultItem
            {
                JobId = run.Info.Id, Match = matched ? MatchStatus.Matched : MatchStatus.NotMatched,
                Coverage = ReadCoverage.Complete, CountComplete = true, Provider = FileHashContract.Provider,
                SourceHash = values.Single(value => value.Algorithm == FileHashAlgorithm.Sha256).Value,
                FileHashes = values.Where(value => run.HashAlgorithms.Contains(value.Algorithm)).ToArray(),
                RuleResults = matches.Select((value, index) => new RuleResult(run.RuleIds[index],
                    value ? MatchStatus.Matched : MatchStatus.NotMatched, 0, true)).ToArray()
            }, member);
        }).ToArray();
    }
    private static async Task<FileHashValue[]> ComputeInternalFileHashesAsync(Stream input, long size,
        FileHashAlgorithm[] algorithms, CancellationToken token)
    {
        var hashes = new List<IncrementalHash>(algorithms.Length);
        try
        {
            foreach (var algorithm in algorithms) hashes.Add(IncrementalHash.CreateHash(algorithm switch
            {
                FileHashAlgorithm.Md5 => HashAlgorithmName.MD5, FileHashAlgorithm.Sha1 => HashAlgorithmName.SHA1,
                FileHashAlgorithm.Sha256 => HashAlgorithmName.SHA256, FileHashAlgorithm.Sha512 => HashAlgorithmName.SHA512,
                _ => throw new ArgumentException("文件校验方法无效。")
            }));
            var buffer = new byte[65536]; long total = 0;
            while (true)
            {
                token.ThrowIfCancellationRequested();
                var read = await input.ReadAsync(buffer.AsMemory(), token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                if (read == 0) break;
                if (read > size - total) throw new InvalidDataException("内部文件大小无法确认。");
                foreach (var hash in hashes) hash.AppendData(buffer, 0, read);
                total += read;
            }
            token.ThrowIfCancellationRequested();
            if (total != size) throw new InvalidDataException("内部文件读取不完整。");
            return hashes.Select((hash, index) => new FileHashValue(algorithms[index], Convert.ToHexString(hash.GetHashAndReset()))).ToArray();
        }
        catch (CryptographicException error) { throw new IOException("文件校验方法暂不可用。", error); }
        finally { foreach (var hash in hashes) hash.Dispose(); }
    }

}
