using System.Runtime.InteropServices;
using System.Text;

namespace Search.Engine;

public sealed partial class CompiledCondition
{
    // An unresolved long line may contain arbitrarily many positions. Keep a bounded
    // prefix in memory, then retain ordered events on the caller's owned scratch stream.
    private sealed class LineEvidence(Func<Stream>? openScratch) : IDisposable
    {
        private const int InMemoryHits = 8192;
        private const int InMemoryCharacters = 256 * 1024;
        private readonly List<LineHit> hits = [];
        private Stream? scratch;
        private BinaryWriter? writer;
        private string? previousBlock;
        private int characters;
        private ulong pendingRoots;
        private bool spilling;

        internal bool HasHits => hits.Count != 0 || spilling;

        internal void Add(LineHit hit, CancellationToken token)
        {
            pendingRoots |= hit.Roots;
            if (!spilling)
            {
                var newCharacters = ReferenceEquals(previousBlock, hit.Block) ? 0 : hit.Block.Length;
                if (hits.Count < InMemoryHits && characters + newCharacters <= InMemoryCharacters)
                {
                    hits.Add(hit);
                    previousBlock = hit.Block;
                    characters += newCharacters;
                    return;
                }
                StartSpill(token);
            }
            Write(hit);
        }

        private void StartSpill(CancellationToken token)
        {
            if (scratch is null)
            {
                scratch = openScratch?.Invoke() ?? throw new IOException("长行的临时匹配位置无法保存。");
                if (!scratch.CanRead || !scratch.CanWrite || !scratch.CanSeek || scratch.Length != 0)
                    throw new IOException("长行的临时匹配位置不可用。");
                writer = new(scratch, Encoding.UTF8, leaveOpen: true);
            }
            spilling = true;
            previousBlock = null;
            foreach (var hit in hits) { token.ThrowIfCancellationRequested(); Write(hit); }
            hits.Clear();
        }

        private void Write(LineHit hit)
        {
            var output = writer!;
            if (!ReferenceEquals(previousBlock, hit.Block))
            {
                output.Write((byte)0);
                output.Write(hit.Block.Length);
                output.Write(MemoryMarshal.AsBytes(hit.Block.AsSpan()));
                previousBlock = hit.Block;
            }
            output.Write((byte)1);
            output.Write(hit.Offset);
            output.Write(hit.Length);
            output.Write(hit.WordId);
            output.Write(hit.Roots);
            output.Write(hit.Start);
        }

        internal void Flush(ulong keep, Action<LineHit> emit, CancellationToken token)
        {
            if (!HasHits) return;
            if (spilling)
            {
                writer!.Flush();
                var stream = scratch!;
                var end = stream.Length;
                stream.Position = 0;
                using var input = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);
                string? block = null;
                while ((pendingRoots & keep) != 0 && stream.Position < end)
                {
                    token.ThrowIfCancellationRequested();
                    switch (input.ReadByte())
                    {
                        case 0:
                            var size = input.ReadInt32();
                            if (size is < 1 or > 128 * 1024) throw new InvalidDataException("长行匹配缓存中的文字范围无效。");
                            block = string.Create(size, stream, static (buffer, source) => source.ReadExactly(MemoryMarshal.AsBytes(buffer)));
                            break;
                        case 1 when block is not null:
                            var hit = new LineHit(input.ReadInt64(), input.ReadInt32(), input.ReadInt32(), input.ReadUInt64(), block, input.ReadInt32());
                            if (hit.Length < 1 || hit.Start < 0 || hit.Start > block.Length - hit.Length)
                                throw new InvalidDataException("长行匹配缓存中的命中位置无效。");
                            Send(hit);
                            break;
                        default: throw new InvalidDataException("长行匹配缓存不完整。");
                    }
                }
                stream.SetLength(0);
                stream.Position = 0;
                spilling = false;
            }
            else
                foreach (var hit in hits) { token.ThrowIfCancellationRequested(); Send(hit); }
            hits.Clear();
            pendingRoots = 0;
            characters = 0;
            previousBlock = null;

            void Send(LineHit hit)
            {
                var roots = hit.Roots & keep;
                if (roots != 0) emit(hit with { Roots = roots });
            }
        }

        public void Dispose()
        {
            try { writer?.Dispose(); }
            finally { scratch?.Dispose(); }
        }
    }
}
