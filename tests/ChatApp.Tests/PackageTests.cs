using System.IO.Compression;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text.Json;
using Xunit;

namespace ChatApp.Tests;

public sealed class PackageTests
{
    [Fact]
    public void LinuxArchiveContainsRuntimeDependenciesAndCallableHandlers()
    {
        using var archive = ZipFile.OpenRead(Path.Combine(AppContext.BaseDirectory, "../../../../../artifacts/ChatApp.zip"));
        using var runtime = JsonDocument.Parse(archive.GetEntry("ChatApp.runtimeconfig.json")!.Open());
        Assert.Equal("net10.0", runtime.RootElement.GetProperty("runtimeOptions").GetProperty("tfm").GetString());
        using var deps = JsonDocument.Parse(archive.GetEntry("ChatApp.deps.json")!.Open());
        var target = deps.RootElement.GetProperty("runtimeTarget").GetProperty("name").GetString()!;
        Assert.Equal(".NETCoreApp,Version=v10.0/linux-x64", target);
        foreach (var library in deps.RootElement.GetProperty("targets").GetProperty(target).EnumerateObject())
        {
            if (!library.Value.TryGetProperty("runtime", out var files)) continue;
            foreach (var file in files.EnumerateObject())
                Assert.True(archive.GetEntry(Path.GetFileName(file.Name))?.Length > 0, file.Name);
        }
        using var bytes = new MemoryStream();
        archive.GetEntry("ChatApp.dll")!.Open().CopyTo(bytes);
        bytes.Position = 0;
        using var pe = new PEReader(bytes);
        var metadata = pe.GetMetadataReader();
        Assert.Equal("ChatApp", metadata.GetString(metadata.GetAssemblyDefinition().Name));
        foreach (var operation in new[] { "Connect", "Disconnect", "Request", "Response" })
        {
            var type = metadata.TypeDefinitions.Select(metadata.GetTypeDefinition).Single(t =>
                metadata.GetString(t.Namespace) == "ChatApp.Functions" &&
                metadata.GetString(t.Name) == $"WebSocket{operation}Function");
            Assert.True(type.Attributes.HasFlag(TypeAttributes.Public));
            var methods = type.GetMethods().Select(metadata.GetMethodDefinition)
                .Where(m => (m.Attributes & MethodAttributes.MemberAccessMask) == MethodAttributes.Public);
            Assert.Contains(methods, m => metadata.GetString(m.Name) == ".ctor" && m.GetParameters().Count == 0);
            Assert.Contains(methods, m => metadata.GetString(m.Name) == "HandleAsync" && m.GetParameters().Count == 2);
        }
    }
}
