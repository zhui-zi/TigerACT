using System.ComponentModel;
using Mono.Cecil;
using Mono.Cecil.Cil;
using TigerACT.Host;

namespace TigerACT.UnitTests.Host;

[Trait("Group", "plugins")]
public sealed class LegacyCallbackTests
{
    [Fact]
    public void PostNamazuRetainsDefaultsAndNormalizesOnlyTheNativePath()
    {
        using var module = ReadFixtures();
        var mark = Find(module, nameof(Callbacks.Mark));
        LegacyAssemblyRewriter.WrapWithNativeRuntimeFallback(
            mark, Find(module, nameof(Callbacks.Enabled)), Find(module, nameof(Callbacks.Normalize)),
            Find(module, nameof(Callbacks.Forward)));

        var wrapper = VerifyWrapper(module, mark, nameof(Callbacks.Mark), "__TigerACTNative");
        var parameter = Assert.Single(wrapper.Parameters);
        Assert.True(parameter.IsOptional);
        Assert.Equal("default", parameter.Constant);
        Assert.Equal(["Enabled", "Normalize", mark.Name, "Forward"], Calls(wrapper));
        var branch = Assert.Single(wrapper.Body.Instructions, i => i.OpCode == OpCodes.Brfalse);
        Assert.Equal(OpCodes.Nop, Assert.IsType<Instruction>(branch.Operand).OpCode);
    }

    [Fact]
    public void PictoActSendsAllCommandsToTheBrokerAndOnlyActorRemovalsToTheOriginal()
    {
        using var module = ReadFixtures();
        var draw = Find(module, nameof(Callbacks.Draw));
        LegacyAssemblyRewriter.WrapPictoActWithActorRemoval(
            draw, Find(module, nameof(Callbacks.Forward)), Find(module, nameof(Callbacks.Extract)));

        var wrapper = VerifyWrapper(module, draw, nameof(Callbacks.Draw), "__TigerACTActorRemoval");
        Assert.False(wrapper.IsStatic);
        Assert.Equal(MetadataType.String, Assert.Single(wrapper.Parameters).ParameterType.MetadataType);
        Assert.Equal(["Forward", "Extract", "IsNullOrWhiteSpace", draw.Name], Calls(wrapper));
        var branch = Assert.Single(wrapper.Body.Instructions, i => i.OpCode == OpCodes.Brtrue);
        Assert.Equal(OpCodes.Ret, Assert.IsType<Instruction>(branch.Operand).OpCode);
    }

    [Theory]
    [InlineData(nameof(Callbacks.Forward))]
    [InlineData(nameof(Callbacks.WrongParameter))]
    [InlineData(nameof(Callbacks.WrongArity))]
    public void PictoActRejectsIncompatibleCallbacksBeforeChangingTheModule(string name)
    {
        using var module = ReadFixtures();
        var original = Find(module, name);
        Assert.Throws<InvalidOperationException>(() => LegacyAssemblyRewriter.WrapPictoActWithActorRemoval(
            original, Find(module, nameof(Callbacks.Forward)), Find(module, nameof(Callbacks.Extract))));
        Assert.Same(original, Find(module, name));
    }

    private static MethodDefinition VerifyWrapper(
        ModuleDefinition module, MethodDefinition original, string name, string suffix)
    {
        var wrapper = Find(module, name);
        Assert.Equal(name + suffix, original.Name);
        Assert.True(original.IsPrivate);
        Assert.False(original.IsVirtual);
        Assert.Empty(original.CustomAttributes);
        Assert.True(wrapper.IsPublic);
        Assert.True(wrapper.IsVirtual);
        Assert.Contains(wrapper.CustomAttributes, a => a.AttributeType.Name == nameof(DescriptionAttribute));
        var caller = Find(module, nameof(Callbacks.Invoke));
        Assert.Contains(caller.Body.Instructions, i => i.Operand == wrapper);
        Assert.DoesNotContain(caller.Body.Instructions, i => i.Operand == original);
        Assert.Single(wrapper.Body.Instructions, i => i.Operand == original);
        return wrapper;
    }

    private static string[] Calls(MethodDefinition method) =>
        method.Body.Instructions.Where(i => i.OpCode == OpCodes.Call)
            .Select(i => ((MethodReference)i.Operand).Name).ToArray();

    private static ModuleDefinition ReadFixtures() =>
        ModuleDefinition.ReadModule(typeof(LegacyCallbackTests).Assembly.Location);

    private static MethodDefinition Find(ModuleDefinition module, string name) =>
        module.GetTypes().Single(t => t.FullName == typeof(Callbacks).FullName!.Replace('+', '/'))
            .Methods.Single(method => method.Name == name);

    private class Callbacks
    {
        [Description("mark")]
        public virtual void Mark(string text = "default") { }

        [Description("draw")]
        public virtual void Draw(string text) { }

        public static bool Enabled() => true;
        public static string Normalize(string text) => text;
        public static string Extract(string text) => text;
        public static void Forward(string text) { }
        public void WrongParameter(int value) { }
        public void WrongArity() { }

        public void Invoke()
        {
            Mark();
            Draw("payload");
        }
    }
}
