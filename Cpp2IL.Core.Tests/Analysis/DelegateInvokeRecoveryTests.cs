using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Cpp2IL.Core.Analysis;
using Cpp2IL.Core.Graphs;
using Cpp2IL.Core.ISIL;
using Cpp2IL.Core.Model.Contexts;

namespace Cpp2IL.Core.Tests.Analysis;

public class DelegateInvokeRecoveryTests
{
    private ApplicationAnalysisContext _app = null!;
    private AssemblyAnalysisContext _mscorlib = null!;

    [SetUp]
    public void Setup()
    {
        Cpp2IlApi.ResetInternalState();
        _app = TestGameLoader.LoadSimple2019Game();
        _mscorlib = _app.GetAssemblyByName("mscorlib")!;
    }

    [Test]
    public void GenericDelegateIdentityComesFromGenericDefinition()
    {
        var actionDefinition = _mscorlib.GetTypeByFullName("System.Action`1")!;
        var actionOfInt = actionDefinition.MakeGenericInstanceType(_app.SystemTypes.SystemInt32Type);
        var listDefinition = _mscorlib.GetTypeByFullName("System.Collections.Generic.List`1")!;
        var listOfInt = listDefinition.MakeGenericInstanceType(_app.SystemTypes.SystemInt32Type);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(actionDefinition.IsDelegate, Is.True);
            Assert.That(actionOfInt.IsDelegate, Is.True);
            Assert.That(listOfInt.IsDelegate, Is.False);
        }
    }

    [Test]
    public void RunRewritesGenericActionInvokeAndInstantiatesParameter()
    {
        var actionDefinition = _mscorlib.GetTypeByFullName("System.Action`1")!;
        var actionOfInt = actionDefinition.MakeGenericInstanceType(_app.SystemTypes.SystemInt32Type);
        var call = CreateIndirectInvoke(actionOfInt);

        DelegateInvokeRecovery.Run(call.Method);

        Assert.That(call.Instruction.OpCode, Is.EqualTo(OpCode.CallVoid));
        Assert.That(call.Instruction.Operands[0], Is.TypeOf<ConcreteGenericMethodAnalysisContext>());
        var invoke = (ConcreteGenericMethodAnalysisContext)call.Instruction.Operands[0];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(invoke.Name, Is.EqualTo("Invoke"));
            Assert.That(invoke.DeclaringType, Is.TypeOf<GenericInstanceTypeAnalysisContext>());
            Assert.That(invoke.Parameters, Has.Count.EqualTo(1));
            Assert.That(invoke.Parameters[0].ParameterType, Is.SameAs(_app.SystemTypes.SystemInt32Type));
            Assert.That(call.Instruction.Operands[1], Is.SameAs(call.DelegateLocal));
        }
    }

    [Test]
    public void RunRewritesGenericFuncInvokeAndInstantiatesReturnType()
    {
        var funcDefinition = _mscorlib.GetTypeByFullName("System.Func`2")!;
        var func = funcDefinition.MakeGenericInstanceType(
            _app.SystemTypes.SystemInt32Type,
            _app.SystemTypes.SystemStringType);
        var call = CreateIndirectInvoke(func);

        DelegateInvokeRecovery.Run(call.Method);

        Assert.That(call.Instruction.OpCode, Is.EqualTo(OpCode.Call));
        Assert.That(call.Instruction.Operands[0], Is.TypeOf<ConcreteGenericMethodAnalysisContext>());
        var invoke = (ConcreteGenericMethodAnalysisContext)call.Instruction.Operands[0];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(invoke.Parameters, Has.Count.EqualTo(1));
            Assert.That(invoke.Parameters[0].ParameterType, Is.SameAs(_app.SystemTypes.SystemInt32Type));
            Assert.That(invoke.ReturnType, Is.SameAs(_app.SystemTypes.SystemStringType));
            Assert.That(call.Instruction.Operands[2], Is.SameAs(call.DelegateLocal));
        }
    }

    private InvocationFixture CreateIndirectInvoke(GenericInstanceTypeAnalysisContext delegateType)
    {
        var caller = new InjectedMethodAnalysisContext(
            _app.SystemTypes.SystemObjectType,
            "Caller",
            _app.SystemTypes.SystemVoidType,
            MethodAttributes.Public | MethodAttributes.Static,
            []);
        var pointerSize = _app.Binary.is32Bit ? 4 : 8;
        var delegateLocal = new LocalVariable("callback", new Register(null, "X0"), delegateType);
        var targetLocal = new LocalVariable("invokeImpl", new Register(null, "X9"));
        var resultLocal = new LocalVariable("result", new Register(null, "X0"));
        var load = new Instruction(
            0,
            OpCode.Move,
            targetLocal,
            new MemoryOperand(delegateLocal, null, pointerSize * 3));

        var operands = new List<IOperand> { targetLocal, resultLocal };
        operands.AddRange(_app.InstructionSet.CallingConventionResolver!.ResolveForUnmanaged(_app, 0));
        var call = new Instruction(1, OpCode.IndirectCall, operands);

        caller.ControlFlowGraph = new ISILControlFlowGraph([load, call]);
        caller.Locals = [delegateLocal, targetLocal, resultLocal];
        caller.ParameterLocals = [];
        caller.AnalysisWarnings = [];

        return new InvocationFixture(caller, call, delegateLocal);
    }

    private sealed record InvocationFixture(
        MethodAnalysisContext Method,
        Instruction Instruction,
        LocalVariable DelegateLocal);
}
