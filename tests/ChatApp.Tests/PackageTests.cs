using System.IO.Compression;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using Amazon.Lambda.APIGatewayEvents;
using Amazon.Lambda.CloudWatchEvents;
using Amazon.Lambda.Core;
using Amazon.Lambda.Serialization.SystemTextJson;
using Xunit;

namespace ChatApp.Tests;

public sealed class PackageTests
{
    [Fact]
    [Trait("Scope", "Integration")]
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
        using var metadata = new MetadataLoadContext(new ArchiveResolver(archive));
        var assembly = metadata.LoadFromAssemblyName("ChatApp");
        Assert.Equal("ChatApp", assembly.GetName().Name);
        var contextType = RequiredType("Functions.LambdaJsonSerializerContext");
        var serializer = Assert.Single(assembly.GetCustomAttributesData(), attr => attr.AttributeType == MetadataType(typeof(LambdaSerializerAttribute)));
        Assert.Equal(MetadataType(typeof(SourceGeneratorLambdaJsonSerializer<>)).MakeGenericType(contextType), Assert.Single(serializer.ConstructorArguments).Value);

        var messageType = RequiredType("Events.MessageEvent");
        var deliveryEvent = MetadataType(typeof(CloudWatchEvent<>)).MakeGenericType(messageType);
        var proxyRequest = MetadataType(typeof(APIGatewayProxyRequest));
        var proxyResponse = MetadataType(typeof(Task<>)).MakeGenericType(MetadataType(typeof(APIGatewayProxyResponse)));
        foreach (var operation in new[] { "Connect", "Disconnect", "Request", "Response" })
        {
            var type = RequiredType($"Functions.WebSocket{operation}Function");
            Assert.True(type.IsPublic);
            Assert.NotNull(type.GetConstructor(Type.EmptyTypes));
            var request = operation == "Response" ? deliveryEvent : proxyRequest;
            var callable = type.GetMethod("HandleAsync", BindingFlags.Public | BindingFlags.Instance, [request, MetadataType(typeof(ILambdaContext))]);
            Assert.NotNull(callable);
            Assert.Equal(operation == "Response" ? MetadataType(typeof(Task)) : proxyResponse, callable.ReturnType);
        }

        Type RequiredType(string name) => assembly.GetType($"ChatApp.{name}", throwOnError: true)!;
        Type MetadataType(Type type) => metadata.LoadFromAssemblyName(type.Assembly.GetName()).GetType(type.FullName!, throwOnError: true)!;
    }

    private sealed class ArchiveResolver(ZipArchive archive) : MetadataAssemblyResolver
    {
        private readonly PathAssemblyResolver framework = new(Directory.GetFiles(RuntimeEnvironment.GetRuntimeDirectory(), "*.dll"));

        public override Assembly? Resolve(MetadataLoadContext context, AssemblyName assemblyName)
        {
            if (archive.GetEntry($"{assemblyName.Name}.dll") is not { } entry)
                return framework.Resolve(context, assemblyName);

            using var stream = entry.Open();
            using var bytes = new MemoryStream();
            stream.CopyTo(bytes);
            return context.LoadFromByteArray(bytes.ToArray());
        }
    }
}
