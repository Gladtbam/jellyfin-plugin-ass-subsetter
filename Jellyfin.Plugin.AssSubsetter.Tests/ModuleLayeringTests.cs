using System.Collections.Frozen;
using System.Reflection;
using System.Reflection.Emit;
using Jellyfin.Plugin.AssSubsetter.Core;
using Xunit;

namespace Jellyfin.Plugin.AssSubsetter.Tests;

public sealed class ModuleLayeringTests
{
    private const string Root = "Jellyfin.Plugin.AssSubsetter";
    private const BindingFlags Declared = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly;

    // Each module may use only the ones above it.
    private static readonly string[] _modules =
    [
        "Models",
        "Fonts.Domain",
        "Configuration",
        "Fonts.Naming",
        "Fonts.Persistence",
        "Fonts.Inventory",
        "Native",
        "Core.Script",
        "Helpers",
        "Fonts.Analysis",
        "Fonts.Maintenance",
        "Fonts.Scanning",
        "Fonts.Runtime",
        "Core",
        "Services",
        "ScheduledTasks",
        "Fonts.Api",
        "Middleware",
        string.Empty,
    ];

    private static readonly FrozenDictionary<short, OpCode> _opCodes = typeof(OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static)
        .Select(field => (OpCode)field.GetValue(null)!)
        .ToFrozenDictionary(code => code.Value);

    [Fact]
    public void Modules_ShouldUseOnlyTheModulesBelowThem()
    {
        var assembly = typeof(AssProcessor).Assembly;
        var seen = new HashSet<string>();
        var violations = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var type in assembly.GetTypes().Where(type => ModuleOf(type) is not null))
        {
            var module = ModuleOf(type)!;
            seen.Add(module);
            foreach (var used in UsedTypes(type).SelectMany(Parts).Where(used => used.Assembly == assembly))
            {
                // The plugin class holds the running instance and its version.
                if (ModuleOf(used) is { } usedModule && usedModule != module && used != typeof(Plugin)
                    && (!_modules.Contains(module) || Array.IndexOf(_modules, usedModule) > Array.IndexOf(_modules, module)))
                {
                    violations.Add($"{module} -> {usedModule}: {Outermost(type).Name} uses {Outermost(used).Name}");
                }
            }
        }

        Assert.Empty(violations);
        Assert.Equal(_modules.Order(StringComparer.Ordinal), seen.Order(StringComparer.Ordinal));
    }

    private static string? ModuleOf(Type type)
        => type.Namespace is { } name && (name == Root || name.StartsWith(Root + ".", StringComparison.Ordinal))
            ? name[Root.Length..].TrimStart('.')
            : null;

    private static Type Outermost(Type type) => type.DeclaringType is { } outer ? Outermost(outer) : type;

    private static IEnumerable<Type> Parts(Type type)
    {
        if (type.HasElementType)
        {
            return Parts(type.GetElementType()!);
        }

        return type.IsGenericParameter ? [] : type.IsGenericType ? [type.GetGenericTypeDefinition(), .. type.GetGenericArguments().SelectMany(Parts)] : [type];
    }

    private static IEnumerable<Type> UsedTypes(Type type)
    {
        if (type.BaseType is { } baseType)
        {
            yield return baseType;
        }

        foreach (var used in type.GetInterfaces().Concat(type.GetFields(Declared).Select(field => field.FieldType)))
        {
            yield return used;
        }

        foreach (var method in type.GetMethods(Declared).Cast<MethodBase>().Concat(type.GetConstructors(Declared)))
        {
            foreach (var used in Signature(method).Concat(BodyTypes(method)))
            {
                yield return used;
            }
        }
    }

    private static IEnumerable<Type> Signature(MethodBase method)
        => method.GetParameters().Select(parameter => parameter.ParameterType).Concat(method is MethodInfo info ? [info.ReturnType] : []);

    private static IEnumerable<Type> BodyTypes(MethodBase method)
    {
        if (method.GetMethodBody() is not { } body || body.GetILAsByteArray() is not { } code)
        {
            yield break;
        }

        foreach (var local in body.LocalVariables)
        {
            yield return local.LocalType;
        }

        var typeArguments = method.DeclaringType!.IsGenericType ? method.DeclaringType.GetGenericArguments() : null;
        var methodArguments = method.IsGenericMethod ? method.GetGenericArguments() : null;
        for (var position = 0; position < code.Length;)
        {
            var value = code[position] == 0xFE ? unchecked((short)(0xFE00 | code[position + 1])) : code[position];
            position += value < 0 ? 2 : 1;
            var operand = _opCodes[value].OperandType;
            if (operand is OperandType.InlineField or OperandType.InlineMethod or OperandType.InlineType or OperandType.InlineTok)
            {
                var member = method.Module.ResolveMember(BitConverter.ToInt32(code, position), typeArguments, methodArguments)!;
                if ((member as Type ?? member.DeclaringType) is { } used)
                {
                    yield return used;
                }

                foreach (var argument in member is MethodInfo { IsGenericMethod: true } generic ? generic.GetGenericArguments() : [])
                {
                    yield return argument;
                }
            }

            position += operand switch
            {
                OperandType.InlineNone => 0,
                OperandType.ShortInlineBrTarget or OperandType.ShortInlineI or OperandType.ShortInlineVar => 1,
                OperandType.InlineVar => 2,
                OperandType.InlineI8 or OperandType.InlineR => 8,
                OperandType.InlineSwitch => 4 + (4 * BitConverter.ToInt32(code, position)),
                _ => 4,
            };
        }
    }
}
