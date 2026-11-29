using System.Reflection;
using System.Runtime.Loader;
using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using QlikCloudCLI.Generator;
using Xunit;

namespace QlikCloudCLI.Generator.Tests;

public sealed class EnumGroupingTests
{
    private const string EnumAttributes = "[Newtonsoft.Json.JsonConverter(typeof(Newtonsoft.Json.Converters.StringEnumConverter))]";
    private const string EnumMembers = "[System.Runtime.Serialization.EnumMember(Value = \"first-wire\")] First = 1, [System.Runtime.Serialization.EnumMember(Value = \"second-wire\")] Second = 2";

    public static IEnumerable<object[]> CompatibleShapes()
    {
        yield return ["{0}", "{0}", false];
        yield return ["{0}?", "{0}?", false];
        yield return ["{0}[]", "{0}[]", true];
        yield return ["{0}?[]", "{0}?[]", true];
        foreach (string sequence in new[] { "System.Collections.Generic.IEnumerable", "System.Collections.Generic.ICollection", "System.Collections.Generic.IList", "System.Collections.Generic.List", "System.Collections.ObjectModel.Collection", "System.Collections.Generic.IReadOnlyList", "System.Collections.Generic.IReadOnlyCollection" })
        {
            yield return ["{0}[]", sequence + "<{0}>", true];
            yield return [sequence + "<{0}>", "{0}[]", true];
        }
        yield return ["System.Collections.Generic.ICollection<{0}?>", "System.Collections.ObjectModel.Collection<{0}?>", true];
    }

    [Theory]
    [MemberData(nameof(CompatibleShapes))]
    public void EquivalentEnumsGroupAndGeneratedCodeCallsOriginalSdkTypes(string listShape, string detailShape, bool collection)
    {
        using var fixture = new Fixture(listShape, detailShape);
        CommandInventory inventory = fixture.Generate(reverseManifest: true);
        EndpointCommandGroup group = Assert.Single(inventory.Commands);
        Assert.Equal("List", group.DefaultParameterSetName);
        Assert.Equal(new[] { "List", "ByWidgetId" }, group.ParameterSetNames);
        CommandParameter list = Assert.Single(group.Operations[0].Parameters, parameter => parameter.Name == "Mode");
        CommandParameter detail = Assert.Single(group.Operations[1].Parameters, parameter => parameter.Name == "Mode");
        string publicType = "global::QlikCloud.EnumWidgets.ListMode" + (listShape.Contains('?') ? "?" : "") + (collection ? "[]" : "");
        Assert.Equal(publicType, list.Type);
        Assert.Equal(publicType, detail.Type);
        Assert.Contains("ListMode", list.ClrType);
        Assert.Contains("DetailMode", detail.ClrType);
        // Generate disposes its MetadataLoadContext; distinct handles and the
        // compiled SDK calls below verify that route binding was not rewritten.
        Assert.NotSame(list.ReflectedType, detail.ReflectedType);

        using JsonDocument catalog = JsonDocument.Parse(File.ReadAllText(Path.Combine(fixture.Output, "commands.json")));
        var catalogParameters = catalog.RootElement.GetProperty("operations").EnumerateArray()
            .SelectMany(operation => operation.GetProperty("parameters").EnumerateArray())
            .Where(parameter => parameter.GetProperty("name").GetString() == "Mode").ToArray();
        Assert.All(catalogParameters, parameter => Assert.Equal(publicType, parameter.GetProperty("type").GetString()));
        Assert.Contains(catalogParameters, parameter => parameter.GetProperty("clrType").GetString()!.Contains("DetailMode", StringComparison.Ordinal));
        string source = fixture.GeneratedSource;
        fixture.Generate(reverseManifest: false);
        Assert.Equal(source, fixture.GeneratedSource);

        using var runtime = fixture.CompileGenerated();
        Type commandType = runtime.CommandType;
        Type publicMode = commandType.GetProperty("Mode")!.PropertyType;
        Type element = publicMode.IsArray ? publicMode.GetElementType()! : publicMode;
        Type enumType = Nullable.GetUnderlyingType(element) ?? element;
        Assert.Equal("QlikCloud.EnumWidgets.ListMode", enumType.FullName);
        object value = Enum.ToObject(enumType, 2);
        if (collection)
        {
            Array values = Array.CreateInstance(element, listShape.Contains('?') ? 3 : 2);
            values.SetValue(Enum.ToObject(enumType, 1), 0);
            values.SetValue(value, 1);
            value = values;
        }
        string expected = collection ? (listShape.Contains('?') ? "1,2,<null>" : "1,2") : "2";
        Assert.Equal("list|ListMode|" + expected, runtime.Invoke("List", value));
        Assert.Equal("detail|DetailMode|" + expected, runtime.Invoke("ByWidgetId", value));
        if (collection || listShape.Contains('?'))
        {
            Assert.Equal("list|ListMode|<null>", runtime.Invoke("List", null));
            Assert.Equal("detail|DetailMode|<null>", runtime.Invoke("ByWidgetId", null));
        }
        if (collection)
        {
            Array empty = Array.CreateInstance(element, 0);
            Assert.Equal("detail|DetailMode|", runtime.Invoke("ByWidgetId", empty));
        }
    }

    [Theory]
    [InlineData("wire")]
    [InlineData("member-name")]
    [InlineData("numeric-value")]
    [InlineData("underlying-type")]
    [InlineData("flags")]
    [InlineData("converter")]
    [InlineData("converter-arguments")]
    [InlineData("numeric-alias")]
    [InlineData("lifecycle")]
    [InlineData("lifecycle-message")]
    [InlineData("member-lifecycle")]
    [InlineData("member-lifecycle-message")]
    [InlineData("nullability")]
    [InlineData("element-nullability")]
    [InlineData("scalar-vs-array")]
    [InlineData("multidimensional-array")]
    [InlineData("jagged-array")]
    public void NonEquivalentEnumContractsFailBeforeWritingGeneratedOutput(string difference)
    {
        string attributes = EnumAttributes, listAttributes = EnumAttributes, members = EnumMembers, listMembers = EnumMembers, underlying = "int";
        string listShape = "{0}?", detailShape = "{0}?";
        switch (difference)
        {
            case "wire": members = members.Replace("first-wire", "different-wire", StringComparison.Ordinal); break;
            case "member-name": members = members.Replace(" First =", " Other =", StringComparison.Ordinal); break;
            case "numeric-value": members = members.Replace("First = 1", "First = 9", StringComparison.Ordinal); break;
            case "underlying-type": underlying = "long"; break;
            case "flags": attributes += "[System.Flags]"; break;
            case "converter": attributes = ""; break;
            case "converter-arguments": attributes = "[Newtonsoft.Json.JsonConverter(typeof(Newtonsoft.Json.Converters.StringEnumConverter), true)]"; break;
            case "numeric-alias": listMembers += ", [System.Runtime.Serialization.EnumMember(Value = \"alias-wire\")] Alias = 1"; members = "[System.Runtime.Serialization.EnumMember(Value = \"alias-wire\")] Alias = 1, " + members; break;
            case "lifecycle": attributes += "[System.Obsolete(\"Old contract.\")]"; break;
            case "lifecycle-message": listAttributes += "[System.Obsolete(\"Old contract.\")]"; attributes += "[System.Obsolete(\"Different contract.\")]"; break;
            case "member-lifecycle": members = "[System.Obsolete(\"Old member.\")]" + members; break;
            case "member-lifecycle-message": listMembers = "[System.Obsolete(\"Old member.\")]" + listMembers; members = "[System.Obsolete(\"Different member.\")]" + members; break;
            case "nullability": detailShape = "{0}"; break;
            case "element-nullability": listShape = "{0}?[]"; detailShape = "{0}[]"; break;
            case "scalar-vs-array": detailShape = "{0}?[]"; break;
            case "multidimensional-array": listShape = detailShape = "{0}[,]"; break;
            case "jagged-array": listShape = detailShape = "{0}[][]"; break;
        }
        using var fixture = new Fixture(listShape, detailShape, listAttributes, attributes, listMembers, members, underlying);
        var error = Assert.Throws<InvalidDataException>(() => fixture.Generate());
        Assert.Contains("incompatible types", error.Message);
        Assert.Contains("Mode", error.Message);
        Assert.False(Directory.Exists(fixture.Output));
    }

    [Fact]
    public void EquivalentFlagsAndLifecycleMetadataDoNotRequireEnumIdentity()
    {
        string attributes = EnumAttributes + "[System.Flags][System.Obsolete(\"Shared lifecycle.\")]";
        string members = "[System.Obsolete(\"Shared member lifecycle.\")]" + EnumMembers;
        using var fixture = new Fixture("{0}?", "{0}?", attributes, attributes, members, members);
        Assert.Single(fixture.Generate().Commands);
        using var runtime = fixture.CompileGenerated();
        Type publicEnum = Nullable.GetUnderlyingType(runtime.CommandType.GetProperty("Mode")!.PropertyType)!;
        Assert.Equal("detail|DetailMode|3", runtime.Invoke("ByWidgetId", Enum.ToObject(publicEnum, 3)));
    }

    [Fact]
    public void UniqueEnumMembersMayBeDeclaredInDifferentOrderWithoutChangingTheirContract()
    {
        const string reversed = "[System.Runtime.Serialization.EnumMember(Value = \"second-wire\")] Second = 2, [System.Runtime.Serialization.EnumMember(Value = \"first-wire\")] First = 1";
        using var fixture = new Fixture("{0}", "{0}", detailMembers: reversed);
        Assert.Single(fixture.Generate().Commands);
        using var runtime = fixture.CompileGenerated();
        Type publicEnum = runtime.CommandType.GetProperty("Mode")!.PropertyType;
        Assert.Equal("detail|DetailMode|2", runtime.Invoke("ByWidgetId", Enum.ToObject(publicEnum, 2)));
    }

    private sealed class Fixture : IDisposable
    {
        private readonly string root = Path.Combine(Path.GetTempPath(), "qlikcloudcli-enum-test-" + Guid.NewGuid().ToString("N"));
        private readonly string assemblyPath;
        public string Output => Path.Combine(root, "generated");
        public string GeneratedSource => File.ReadAllText(Path.Combine(Output, "src", "Get-QCEnumWidgets.cs"));

        public Fixture(string listShape, string detailShape, string listAttributes = EnumAttributes, string detailAttributes = EnumAttributes,
            string listMembers = EnumMembers, string detailMembers = EnumMembers, string detailUnderlying = "int")
        {
            Directory.CreateDirectory(root);
            assemblyPath = Path.Combine(root, "QlikCloud.dll");
            string source = $$"""
                namespace QlikCloud { public class APIResponse<T> { public T Object { get; set; } } }
                namespace QlikCloud.EnumWidgets {
                    {{listAttributes}} public enum ListMode : int { {{listMembers}} }
                    {{detailAttributes}} public enum DetailMode : {{detailUnderlying}} { {{detailMembers}} }
                    public class Client {
                        public Client(object configuration) { }
                        public System.Threading.Tasks.Task<QlikCloud.APIResponse<string>> ListAsync({{string.Format(listShape, "ListMode")}} mode = default, System.Threading.CancellationToken cancellationToken = default)
                            => Result("list|ListMode|", mode);
                        public System.Threading.Tasks.Task<QlikCloud.APIResponse<string>> DetailAsync(string widgetId, {{string.Format(detailShape, "DetailMode")}} mode = default, System.Threading.CancellationToken cancellationToken = default)
                            => Result("detail|DetailMode|", mode);
                        private static System.Threading.Tasks.Task<QlikCloud.APIResponse<string>> Result(string prefix, object mode)
                            => System.Threading.Tasks.Task.FromResult(new QlikCloud.APIResponse<string> { Object = prefix + Describe(mode) });
                        private static string Describe(object value) {
                            if (value == null) return "<null>";
                            if (value is System.Collections.IEnumerable sequence) {
                                var parts = new System.Collections.Generic.List<string>();
                                foreach (object item in sequence) parts.Add(Describe(item));
                                return string.Join(",", parts);
                            }
                            return System.Convert.ToInt64(value, System.Globalization.CultureInfo.InvariantCulture).ToString(System.Globalization.CultureInfo.InvariantCulture);
                        }
                    }
                }
                """;
            Compile(source, "QlikCloud", assemblyPath);
            File.Copy(typeof(Newtonsoft.Json.JsonConverterAttribute).Assembly.Location, Path.Combine(root, "Newtonsoft.Json.dll"));
            File.WriteAllText(Path.Combine(root, "rules.json"), "{\"formatVersion\":1}");
        }

        public CommandInventory Generate(bool reverseManifest = false)
        {
            var operations = new[] {
                new { path = "/api/v1/enum-widgets", method = "get", name = "List", implementation = "generated" },
                new { path = "/api/v1/enum-widgets/{widgetId}", method = "get", name = "Detail", implementation = "generated" }
            };
            File.WriteAllText(Path.Combine(root, "manifest.json"), JsonSerializer.Serialize(new {
                generator = "QlikCloud.Generator", formatVersion = 1, command = "generate",
                apis = new[] { new { api = "enum-widgets", operations = reverseManifest ? operations.Reverse().ToArray() : operations } }
            }));
            return new CmdletGenerator().Generate(assemblyPath, Path.Combine(root, "manifest.json"), Output, Path.Combine(root, "rules.json"));
        }

        public CompiledCommand CompileGenerated()
        {
            string path = Path.Combine(root, "GeneratedCommands.dll");
            Compile(GeneratedSource + RuntimeStub, "GeneratedCommands", path, assemblyPath);
            return new CompiledCommand(assemblyPath, path);
        }

        public void Dispose()
        {
            string full = Path.GetFullPath(root);
            if (Path.GetDirectoryName(full) != Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath()))
                || !Path.GetFileName(full).StartsWith("qlikcloudcli-enum-test-", StringComparison.Ordinal)) throw new InvalidOperationException("Unsafe test cleanup path.");
            Directory.Delete(full, recursive: true);
        }
    }

    private sealed class CompiledCommand : IDisposable
    {
        private readonly AssemblyLoadContext context = new("enum-grouping-fixture-" + Guid.NewGuid(), isCollectible: true);
        public Type CommandType { get; }
        public CompiledCommand(string fixture, string generated)
        {
            using var fixtureBytes = new MemoryStream(File.ReadAllBytes(fixture));
            context.LoadFromStream(fixtureBytes);
            using var generatedBytes = new MemoryStream(File.ReadAllBytes(generated));
            CommandType = context.LoadFromStream(generatedBytes).GetType("QlikCloudCLI.Generated.GetQCEnumWidgetsCommand", true)!;
        }
        public string Invoke(string parameterSet, object? mode)
        {
            object command = Activator.CreateInstance(CommandType)!;
            CommandType.GetProperty("Mode")!.SetValue(command, mode);
            CommandType.GetProperty("WidgetId")!.SetValue(command, "fixture-id");
            CommandType.GetMethod("InvokeForTest")!.Invoke(command, [parameterSet]);
            object result = CommandType.GetProperty("Result")!.GetValue(command)!;
            return (string)result.GetType().GetProperty("Object")!.GetValue(result)!;
        }
        public void Dispose() => context.Unload();
    }

    private static void Compile(string source, string assemblyName, string destination, params string[] additionalReferences)
    {
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Append(typeof(Newtonsoft.Json.JsonConverterAttribute).Assembly.Location).Concat(additionalReferences).Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(path => MetadataReference.CreateFromFile(path));
        CSharpCompilation compilation = CSharpCompilation.Create(assemblyName, [CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.CSharp7_1))],
            references, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        var result = compilation.Emit(destination);
        Assert.True(result.Success, string.Join(Environment.NewLine, result.Diagnostics.Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)));
    }

    private const string RuntimeStub = """
        namespace System.Management.Automation {
            [System.AttributeUsage(System.AttributeTargets.Class)] public class CmdletAttribute : System.Attribute { public CmdletAttribute(string verb, string noun) {} public string DefaultParameterSetName { get; set; } public bool SupportsShouldProcess { get; set; } public ConfirmImpact ConfirmImpact { get; set; } }
            [System.AttributeUsage(System.AttributeTargets.Class, AllowMultiple=true)] public class OutputTypeAttribute : System.Attribute { public OutputTypeAttribute(System.Type type) {} public string[] ParameterSetName { get; set; } }
            [System.AttributeUsage(System.AttributeTargets.Property, AllowMultiple=true)] public class ParameterAttribute : System.Attribute { public string ParameterSetName { get; set; } public bool Mandatory { get; set; } public bool ValueFromPipeline { get; set; } public bool ValueFromPipelineByPropertyName { get; set; } }
            public class AliasAttribute : System.Attribute { public AliasAttribute(params string[] names) {} }
            public enum ConfirmImpact { Medium } public enum ErrorCategory { InvalidArgument }
            public class ErrorRecord { public ErrorRecord(System.Exception exception, string id, ErrorCategory category, object target) {} }
        }
        namespace QlikCloudCLI.Runtime {
            public class FixtureClient { public object Config { get; } = new object(); }
            public class FixtureConnection { public FixtureClient QCSClient { get; } = new FixtureClient(); }
            public abstract class PSApiCmdlet {
                public string ParameterSetName { get; private set; }
                public FixtureConnection Connection { get; } = new FixtureConnection();
                public object Result { get; private set; }
                protected abstract void ProcessRecord();
                public void InvokeForTest(string parameterSet) { ParameterSetName = parameterSet; ProcessRecord(); }
                protected void ExecuteApi(System.Func<System.Threading.CancellationToken, System.Threading.Tasks.Task<object>> action, string target, string command, bool supportsShouldProcess) { Result = action(System.Threading.CancellationToken.None).GetAwaiter().GetResult(); }
                protected void WriteWarning(string message) { }
                protected void ThrowTerminatingError(System.Management.Automation.ErrorRecord error) { throw new System.InvalidOperationException("Unexpected generated routing error."); }
            }
        }
        """;
}
