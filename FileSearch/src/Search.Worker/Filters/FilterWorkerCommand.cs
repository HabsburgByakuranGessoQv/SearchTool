using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using Search.Contracts;
using Search.Infrastructure.Files;

namespace Search.Worker.Filters;

internal static class FilterWorkerCommand
{
    internal static int Run()
    {
        var initialized = false;
        try
        {
            RestrictedFilterProcess.Require();
            var root = LocalSourcePathPolicy.Validate(Environment.CurrentDirectory);
            var requestPath = LocalSourcePathPolicy.Validate(Path.Combine(root, "request.json"));
            using var input = new FileStream(requestPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (input.Length is < 2 or > FilterWorkerContract.MaximumRequestBytes) throw new InvalidDataException();
            var bytes = new byte[(int)input.Length]; input.ReadExactly(bytes);
            if (input.ReadByte() != -1) throw new InvalidDataException();
            using var document = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 3 });
            if (document.RootElement.ValueKind != JsonValueKind.Object) throw new InvalidDataException();
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var field in document.RootElement.EnumerateObject())
                if (!names.Add(field.Name)) throw new InvalidDataException();
            var options = new JsonSerializerOptions(Protocol.Json)
            { UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, PropertyNameCaseInsensitive = false };
            var request = document.RootElement.Deserialize<FilterWorkerRequest>(options) ?? throw new InvalidDataException();
            FilterWorkerContract.Validate(request);
            var source = Path.Combine(root, "input" + request.Extension.ToLowerInvariant());
            var status = CoInitializeEx(IntPtr.Zero, 2 | 4);
            if (status < 0) Marshal.ThrowExceptionForHR(status);
            initialized = true;
            var response = FilterModuleReader.Read(request, source);
            var outputPath = LocalSourcePathPolicy.Validate(Path.Combine(root, "result.json"));
            var temporary = LocalSourcePathPolicy.Validate(outputPath + ".writing");
            using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(output, response, Protocol.Json);
                if (output.Length > FilterWorkerContract.MaximumOutputBytes) throw new InvalidDataException();
                output.Flush(true);
            }
            File.Move(temporary, outputPath, overwrite: false);
            return 0;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            Console.Error.WriteLine("IFilter read failed: " + error.GetType().Name);
            return 3;
        }
        finally { if (initialized) CoUninitialize(); }
    }
    [DllImport("ole32.dll")] private static extern int CoInitializeEx(IntPtr reserved, uint mode);
    [DllImport("ole32.dll")] private static extern void CoUninitialize();
}
