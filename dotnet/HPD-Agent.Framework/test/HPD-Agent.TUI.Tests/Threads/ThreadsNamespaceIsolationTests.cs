using System.Reflection;
using HPD.Agent.TUI.Threads;

namespace HPD.Agent.TUI.Tests.Threads;

/// <summary>The thread projection and controller do not depend on HPD.TUI: only the adapters in HPD.Agent.TUI do.</summary>
public sealed class ThreadsNamespaceIsolationTests
{
    private const BindingFlags All = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;

    [Fact]
    public void ThreadsTypes_DoNotReferenceHpdTui()
    {
        var tui = typeof(HPD.TUI.Core.ITuiDispatcher).Assembly;
        var types = typeof(ThreadProjection).Assembly.GetTypes()
            .Where(type => type.Namespace == typeof(ThreadProjection).Namespace)
            .ToArray();
        Assert.Contains(typeof(AgentThread), types);

        var offenders = new List<string>();
        foreach (var type in types)
        {
            foreach (var (where, used) in Uses(type))
            {
                if (Expand(used).Any(candidate => candidate.Assembly == tui))
                    offenders.Add($"{type.FullName}: {where} uses {used.FullName}");
            }
            foreach (var method in type.GetMethods(All).Cast<MethodBase>().Concat(type.GetConstructors(All)))
            {
                var body = method.GetMethodBody();
                if (body is null)
                    continue;
                foreach (var local in body.LocalVariables)
                {
                    if (Expand(local.LocalType).Any(candidate => candidate.Assembly == tui))
                        offenders.Add($"{type.FullName}.{method.Name}: local of type {local.LocalType.FullName}");
                }
            }
        }

        Assert.Empty(offenders);
    }

    private static IEnumerable<(string Where, Type Used)> Uses(Type type)
    {
        if (type.BaseType is { } baseType)
            yield return ("base type", baseType);
        foreach (var contract in type.GetInterfaces())
            yield return ("interface", contract);
        foreach (var field in type.GetFields(All))
            yield return ("field " + field.Name, field.FieldType);
        foreach (var property in type.GetProperties(All))
            yield return ("property " + property.Name, property.PropertyType);
        foreach (var evt in type.GetEvents(All))
            yield return ("event " + evt.Name, evt.EventHandlerType!);
        foreach (var method in type.GetMethods(All))
        {
            yield return ("method " + method.Name, method.ReturnType);
            foreach (var parameter in method.GetParameters())
                yield return ("method " + method.Name, parameter.ParameterType);
        }
        foreach (var constructor in type.GetConstructors(All))
        {
            foreach (var parameter in constructor.GetParameters())
                yield return ("constructor", parameter.ParameterType);
        }
    }

    private static IEnumerable<Type> Expand(Type type)
    {
        if (type.HasElementType)
        {
            foreach (var element in Expand(type.GetElementType()!))
                yield return element;
            yield break;
        }
        yield return type;
        if (!type.IsGenericType)
            yield break;
        foreach (var argument in type.GetGenericArguments())
        {
            if (argument.IsGenericParameter)
                continue;
            foreach (var nested in Expand(argument))
                yield return nested;
        }
    }
}
