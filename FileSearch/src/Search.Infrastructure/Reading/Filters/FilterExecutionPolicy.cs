using System.Collections.Frozen;
using System.Runtime.InteropServices;
using Search.Contracts;
using Search.Infrastructure.Files;

namespace Search.Infrastructure.Reading.Filters;

// Only an explicit, separately authorized host configuration may create this
// policy. Registry observations, saved result identities and imported packages
// are not accepted as approval sources. No persistence or public activation yet.
internal sealed record FilterModuleApproval(string Extension, string ModulePath,
    string ModuleSha256, Guid FilterClass, string Architecture);

internal sealed class FilterExecutionPolicy
{
    private readonly FrozenDictionary<string, FilterModuleApproval> modules;
    internal bool Enabled { get; }
    internal FilterExecutionPolicy(bool enabled, IEnumerable<FilterModuleApproval> approvedModules)
    {
        ArgumentNullException.ThrowIfNull(approvedModules);
        var selected = new Dictionary<string, FilterModuleApproval>(StringComparer.OrdinalIgnoreCase);
        foreach (var module in approvedModules)
        {
            if (module is null || selected.Count >= 64) throw new ArgumentException("IFilter批准清单无效或超过预算。");
            var request = new FilterWorkerRequest(FilterWorkerContract.Format, Guid.NewGuid().ToString("N"),
                module.Extension, module.ModulePath, module.ModuleSha256, module.FilterClass, module.Architecture, new string('0', 64), 0);
            FilterWorkerContract.Validate(request);
            var path = LocalSourcePathPolicy.Validate(module.ModulePath);
            if (!string.Equals(Path.GetDirectoryName(path), Environment.SystemDirectory, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(Path.GetExtension(path), ".dll", StringComparison.OrdinalIgnoreCase) ||
                module.Architecture != RuntimeInformation.ProcessArchitecture.ToString())
                throw new ArgumentException("IFilter批准模块必须为同位数系统目录DLL。");
            var frozen = module with { Extension = module.Extension.ToLowerInvariant(), ModulePath = path };
            if (!selected.TryAdd(frozen.Extension, frozen)) throw new ArgumentException("IFilter文件类型批准重复。");
        }
        Enabled = enabled; modules = selected.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);
    }
    internal FilterModuleApproval Select(string extension)
    {
        if (!Enabled) throw new NotSupportedException("IFilter模块已停用，未改用其他读取器。");
        if (!modules.TryGetValue(extension, out var module))
            throw new NotSupportedException("此文件类型没有独立批准的IFilter模块。");
        return module;
    }
    internal FilterWorkerRequest Request(string extension, string sourceHash, long sourceBytes)
    {
        var module = Select(extension);
        var request = new FilterWorkerRequest(FilterWorkerContract.Format, Guid.NewGuid().ToString("N"), module.Extension,
            module.ModulePath, module.ModuleSha256, module.FilterClass, module.Architecture, sourceHash, sourceBytes);
        FilterWorkerContract.Validate(request); return request;
    }
}
