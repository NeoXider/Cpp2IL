using System.Reflection;
using Cpp2IL.Core.Analysis;
using Cpp2IL.Core.Graphs;
using Cpp2IL.Core.Il2CppApiFunctions;
using Cpp2IL.Core.ISIL;
using Cpp2IL.Core.Model.Contexts;

namespace Cpp2IL.Core.Tests;

public class KeyFunctionRecoveryTests
{
    [SetUp]
    public void Setup()
    {
        Cpp2IlApi.ResetInternalState();
        TestGameLoader.LoadSimple2019Game();
    }

    [Test]
    public void Box_UsesTypedAddressWhenRuntimeClassGlobalIsUnresolved()
    {
        var app = Cpp2IlApi.CurrentAppContext!;
        var value = new LocalVariable("value", new Register(null, "X1"), app.SystemTypes.SystemInt32Type);
        var result = new LocalVariable("result", new Register(null, "X0"), app.SystemTypes.SystemObjectType);
        var call = new Instruction(0, OpCode.Call,
            new StringLiteral(nameof(BaseKeyFunctionAddresses.il2cpp_vm_object_box)),
            result,
            Imm(0x1234), // unresolved post-v27 runtime class global
            new AddressOf(value));

        var method = new InjectedMethodAnalysisContext(
            app.SystemTypes.SystemObjectType,
            "BoxCaller",
            app.SystemTypes.SystemObjectType,
            MethodAttributes.Public | MethodAttributes.Static,
            []);
        method.ControlFlowGraph = new ISILControlFlowGraph([call, new Instruction(1, OpCode.Return, result)]);

        KeyFunctionRecovery.Run(method);

        Assert.That(call.OpCode, Is.EqualTo(OpCode.Box));
        Assert.That(call.Operands, Is.EqualTo(new IOperand[] { result, app.SystemTypes.SystemInt32Type, new AddressOf(value) }));
    }
}
