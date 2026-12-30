namespace HPD.Environment.HostProcess;

using System.Text;
using HPD.Environment.Contracts;

/// <summary>The programs of a unit, which its specification carries because every process in it has them.</summary>
internal static class HostUnitPrograms
{
    private static readonly SchemaId Schema = new("hpd.environment.host-process.program.v1");

    public static ProviderExtensionData Extension(SandboxProgram program) => new(
        HostProcessProviderDescriptor.ProviderId, Schema, new ContentType("text/plain"),
        Encoding.UTF8.GetBytes(string.Join('\0', program.Commands.SelectMany(static command => new[] { command.Key, command.Value }).Prepend(program.Path))));

    public static IReadOnlyList<SandboxProgram> Read(ExecutionUnitSpec spec) => spec.ProviderExtensions
        .Where(static extension => extension.SchemaId.Equals(Schema))
        .Select(static extension => Encoding.UTF8.GetString(extension.Payload.Span).Split('\0'))
        .Select(static fields => new SandboxProgram
        {
            Path = fields[0],
            Commands = fields.Skip(1).Chunk(2).ToDictionary(static command => command[0], static command => command[1], StringComparer.Ordinal),
        }).ToArray();
}
