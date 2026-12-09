using System.Collections.Generic;
using System.Reflection;
using Cpp2IL.Core.Analysis;
using Cpp2IL.Core.Graphs;
using Cpp2IL.Core.ISIL;
using Cpp2IL.Core.Model.Contexts;

namespace Cpp2IL.Core.Tests.Analysis;

public class AddressArithmeticFolderTests
{
    private static LocalVariable Local(string name) => new(name, new Register(null, name));

    private static bool RunFold(List<Instruction> instructions)
        => AddressArithmeticFolder.Run(new ISILControlFlowGraph(instructions));

    private static MemoryOperand MemoryOf(Instruction instruction, int operandIndex)
        => (MemoryOperand)instruction.Operands[operandIndex];

    private static void AssertFolded(MemoryOperand memory, LocalVariable expectedBase, long expectedAddend)
    {
        Assert.That(memory.Base, Is.SameAs(expectedBase), "the access base should be folded back to the object base");
        Assert.That(memory.Addend, Is.EqualTo(expectedAddend), "the folded displacement should be the sum of both offsets");
    }

    [Test]
    public void FoldsAddIntoLoad()
    {
        var baseLocal = Local("base");
        var t = Local("t");
        var x = Local("x");

        // t := base + 0x40; x := [t + 0]  ==>  x := [base + 0x40] (the ARM64 scratch-register shape)
        var instructions = new List<Instruction>
        {
            new(0, OpCode.Add, t, baseLocal, Imm(0x40)),
            new(1, OpCode.Move, x, new MemoryOperand(t, null, 0, 0)),
            new(2, OpCode.Return, x),
        };

        Assert.That(RunFold(instructions), Is.True);
        AssertFolded(MemoryOf(instructions[1], 1), baseLocal, 0x40);
        Assert.That(instructions[0].OpCode, Is.EqualTo(OpCode.Add), "the defining arithmetic is left for dead-code elimination, not deleted here");
    }

    [Test]
    public void FoldsAddIntoStore()
    {
        var baseLocal = Local("base");
        var t = Local("t");
        var value = Local("value");

        // t := base + 0x40; [t + 8] := value  ==>  [base + 0x48] := value
        var instructions = new List<Instruction>
        {
            new(0, OpCode.Add, t, baseLocal, Imm(0x40)),
            new(1, OpCode.Move, new MemoryOperand(t, null, 8, 0), value),
            new(2, OpCode.Return),
        };

        Assert.That(RunFold(instructions), Is.True);
        AssertFolded(MemoryOf(instructions[1], 0), baseLocal, 0x48);
    }

    [Test]
    public void FoldsSubtractIntoLoad()
    {
        var baseLocal = Local("base");
        var t = Local("t");
        var x = Local("x");

        // t := base - 0x10; x := [t + 0x18]  ==>  x := [base + 8]
        var instructions = new List<Instruction>
        {
            new(0, OpCode.Subtract, t, baseLocal, Imm(0x10)),
            new(1, OpCode.Move, x, new MemoryOperand(t, null, 0x18, 0)),
            new(2, OpCode.Return, x),
        };

        Assert.That(RunFold(instructions), Is.True);
        AssertFolded(MemoryOf(instructions[1], 1), baseLocal, 8);
    }

    [Test]
    public void FoldsImmediateFirstAdd()
    {
        var baseLocal = Local("base");
        var t = Local("t");
        var x = Local("x");

        // t := 0x40 + base; x := [t + 0]  ==>  x := [base + 0x40] (add is commutative)
        var instructions = new List<Instruction>
        {
            new(0, OpCode.Add, t, Imm(0x40), baseLocal),
            new(1, OpCode.Move, x, new MemoryOperand(t, null, 0, 0)),
            new(2, OpCode.Return, x),
        };

        Assert.That(RunFold(instructions), Is.True);
        AssertFolded(MemoryOf(instructions[1], 1), baseLocal, 0x40);
    }

    [Test]
    public void FoldsChainOfAdds()
    {
        var baseLocal = Local("base");
        var t1 = Local("t1");
        var t2 = Local("t2");
        var x = Local("x");

        // t1 := base + 0x10; t2 := t1 + 8; x := [t2 + 4]  ==>  x := [base + 0x1C]
        var instructions = new List<Instruction>
        {
            new(0, OpCode.Add, t1, baseLocal, Imm(0x10)),
            new(1, OpCode.Add, t2, t1, Imm(8)),
            new(2, OpCode.Move, x, new MemoryOperand(t2, null, 4, 0)),
            new(3, OpCode.Return, x),
        };

        Assert.That(RunFold(instructions), Is.True);
        AssertFolded(MemoryOf(instructions[2], 1), baseLocal, 0x1C);
    }

    [Test]
    public void FoldsMixedAddSubtractChain()
    {
        var baseLocal = Local("base");
        var t1 = Local("t1");
        var t2 = Local("t2");
        var x = Local("x");

        // t1 := base + 0x20; t2 := t1 - 8; x := [t2 + 0]  ==>  x := [base + 0x18]
        var instructions = new List<Instruction>
        {
            new(0, OpCode.Add, t1, baseLocal, Imm(0x20)),
            new(1, OpCode.Subtract, t2, t1, Imm(8)),
            new(2, OpCode.Move, x, new MemoryOperand(t2, null, 0, 0)),
            new(3, OpCode.Return, x),
        };

        Assert.That(RunFold(instructions), Is.True);
        AssertFolded(MemoryOf(instructions[2], 1), baseLocal, 0x18);
    }

    [Test]
    public void FoldsThroughCopyOfAddress()
    {
        var baseLocal = Local("base");
        var t1 = Local("t1");
        var t2 = Local("t2");
        var x = Local("x");

        // t1 := base + 0x40; t2 := t1; x := [t2 + 0]  ==>  x := [base + 0x40] (copy chasing)
        var instructions = new List<Instruction>
        {
            new(0, OpCode.Add, t1, baseLocal, Imm(0x40)),
            new(1, OpCode.Move, t2, t1),
            new(2, OpCode.Move, x, new MemoryOperand(t2, null, 0, 0)),
            new(3, OpCode.Return, x),
        };

        Assert.That(RunFold(instructions), Is.True);
        AssertFolded(MemoryOf(instructions[2], 1), baseLocal, 0x40);
    }

    [Test]
    public void FoldsPureCopyChain()
    {
        var q = Local("q");
        var p = Local("p");
        var x = Local("x");

        // p := q; x := [p + 8]  ==>  x := [q + 8]
        var instructions = new List<Instruction>
        {
            new(0, OpCode.Move, p, q),
            new(1, OpCode.Move, x, new MemoryOperand(p, null, 8, 0)),
            new(2, OpCode.Return, x),
        };

        Assert.That(RunFold(instructions), Is.True);
        AssertFolded(MemoryOf(instructions[1], 1), q, 8);
    }

    [Test]
    public void FoldsAddressOfMemoryAccess()
    {
        var baseLocal = Local("base");
        var t = Local("t");
        var x = Local("x");

        // t := base + 0x28; x := &[t + 0]  ==>  x := &[base + 0x28]
        var instructions = new List<Instruction>
        {
            new(0, OpCode.Add, t, baseLocal, Imm(0x28)),
            new(1, OpCode.Move, x, new AddressOf(new MemoryOperand(t, null, 0, 0))),
            new(2, OpCode.Return, x),
        };

        Assert.That(RunFold(instructions), Is.True);

        var addressOf = (AddressOf)instructions[1].Operands[1];
        AssertFolded((MemoryOperand)addressOf.Target, baseLocal, 0x28);
    }

    [Test]
    public void PreservesIndexAndScaleWhenFoldingBase()
    {
        var array = Local("array");
        var index = Local("index");
        var t = Local("t");
        var x = Local("x");

        // t := array + 0x20; x := [t + index*8 + 0]  ==>  x := [array + index*8 + 0x20]
        var instructions = new List<Instruction>
        {
            new(0, OpCode.Add, t, array, Imm(0x20)),
            new(1, OpCode.Move, x, new MemoryOperand(t, index, 0, 8)),
            new(2, OpCode.Return, x),
        };

        Assert.That(RunFold(instructions), Is.True);

        var memory = MemoryOf(instructions[1], 1);
        AssertFolded(memory, array, 0x20);
        Assert.That(memory.Index, Is.SameAs(index), "the index local is untouched");
        Assert.That(memory.Scale, Is.EqualTo(8), "the scale is untouched");
    }

    [Test]
    public void FoldsThroughLoadedPointerAsBase()
    {
        var q = Local("q");
        var p = Local("p");
        var t = Local("t");
        var x = Local("x");

        // p := [q + 0x10] (a load); t := p + 0x28; x := [t + 0]  ==>  x := [p + 0x28]
        // The loaded pointer is a legitimate ultimate base; only its own load is not folded.
        var instructions = new List<Instruction>
        {
            new(0, OpCode.Move, p, new MemoryOperand(q, null, 0x10, 0)),
            new(1, OpCode.Add, t, p, Imm(0x28)),
            new(2, OpCode.Move, x, new MemoryOperand(t, null, 0, 0)),
            new(3, OpCode.Return, x),
        };

        Assert.That(RunFold(instructions), Is.True);
        AssertFolded(MemoryOf(instructions[2], 1), p, 0x28);
        AssertFolded(MemoryOf(instructions[0], 1), q, 0x10);
    }

    [Test]
    public void LeavesAccessThroughUndefinedBaseAlone()
    {
        var p = Local("p");
        var x = Local("x");

        // x := [p + 8] with p never defined here: already in simplest form, nothing to fold.
        var instructions = new List<Instruction>
        {
            new(0, OpCode.Move, x, new MemoryOperand(p, null, 8, 0)),
            new(1, OpCode.Return, x),
        };

        Assert.That(RunFold(instructions), Is.False);
        AssertFolded(MemoryOf(instructions[0], 1), p, 8);
    }

    [Test]
    public void IsIdempotent()
    {
        var baseLocal = Local("base");
        var t = Local("t");
        var x = Local("x");

        var instructions = new List<Instruction>
        {
            new(0, OpCode.Add, t, baseLocal, Imm(0x40)),
            new(1, OpCode.Move, x, new MemoryOperand(t, null, 0, 0)),
            new(2, OpCode.Return, x),
        };

        Assert.That(RunFold(instructions), Is.True);
        Assert.That(RunFold(instructions), Is.False, "a second run finds nothing left to fold");
        AssertFolded(MemoryOf(instructions[1], 1), baseLocal, 0x40);
    }

    [Test]
    public void DoesNotFoldAccessThroughLoadedValue()
    {
        var q = Local("q");
        var p = Local("p");
        var x = Local("x");

        // p := [q + 8] (a load, not an address computation); x := [p + 0] must stay.
        var instructions = new List<Instruction>
        {
            new(0, OpCode.Move, p, new MemoryOperand(q, null, 8, 0)),
            new(1, OpCode.Move, x, new MemoryOperand(p, null, 0, 0)),
            new(2, OpCode.Return, x),
        };

        Assert.That(RunFold(instructions), Is.False);
        AssertFolded(MemoryOf(instructions[1], 1), p, 0);
    }

    [Test]
    public void DoesNotFoldAccessThroughCallResult()
    {
        var p = Local("p");
        var x = Local("x");

        // p := f(); x := [p + 8] must stay.
        var instructions = new List<Instruction>
        {
            new(0, OpCode.Call, Str("f"), p, Imm(0)),
            new(1, OpCode.Move, x, new MemoryOperand(p, null, 8, 0)),
            new(2, OpCode.Return, x),
        };

        Assert.That(RunFold(instructions), Is.False);
        AssertFolded(MemoryOf(instructions[1], 1), p, 8);
    }

    [Test]
    public void DoesNotFoldAddOfTwoLocals()
    {
        var baseLocal = Local("base");
        var other = Local("other");
        var t = Local("t");
        var x = Local("x");

        // t := base + other (a variable offset, not a constant); x := [t + 0] must stay.
        var instructions = new List<Instruction>
        {
            new(0, OpCode.Add, t, baseLocal, other),
            new(1, OpCode.Move, x, new MemoryOperand(t, null, 0, 0)),
            new(2, OpCode.Return, x),
        };

        Assert.That(RunFold(instructions), Is.False);
        AssertFolded(MemoryOf(instructions[1], 1), t, 0);
    }

    [Test]
    public void DoesNotFoldConstantMinusBase()
    {
        var baseLocal = Local("base");
        var t = Local("t");
        var x = Local("x");

        // t := 0x40 - base is not affine in base; x := [t + 0] must stay.
        var instructions = new List<Instruction>
        {
            new(0, OpCode.Subtract, t, Imm(0x40), baseLocal),
            new(1, OpCode.Move, x, new MemoryOperand(t, null, 0, 0)),
            new(2, OpCode.Return, x),
        };

        Assert.That(RunFold(instructions), Is.False);
        AssertFolded(MemoryOf(instructions[1], 1), t, 0);
    }

    [Test]
    public void DoesNotFoldAccessThroughPhi()
    {
        var a = Local("a");
        var b = Local("b");
        var t = Local("t");
        var x = Local("x");

        // t := phi(a, b); x := [t + 8] must stay - a phi is not provably one base + constant.
        var instructions = new List<Instruction>
        {
            new(0, OpCode.Phi, t, a, b),
            new(1, OpCode.Move, x, new MemoryOperand(t, null, 8, 0)),
            new(2, OpCode.Return, x),
        };

        Assert.That(RunFold(instructions), Is.False);
        AssertFolded(MemoryOf(instructions[1], 1), t, 8);
    }

    [Test]
    public void DoesNotFoldMultiplyDefinedBase()
    {
        var baseLocal = Local("base");
        var t = Local("t");
        var x = Local("x");

        // The same local object defined twice (impossible in SSA, possible in a raw fixture):
        // ambiguous, so x := [t + 0] must stay rather than guess which definition reaches it.
        var instructions = new List<Instruction>
        {
            new(0, OpCode.Add, t, baseLocal, Imm(0x10)),
            new(1, OpCode.Add, t, baseLocal, Imm(0x20)),
            new(2, OpCode.Move, x, new MemoryOperand(t, null, 0, 0)),
            new(3, OpCode.Return, x),
        };

        Assert.That(RunFold(instructions), Is.False);
        AssertFolded(MemoryOf(instructions[2], 1), t, 0);
    }

    [Test]
    public void DoesNotFoldScaledRegisterAdd()
    {
        var baseLocal = Local("base");
        var t = Local("t");
        var x = Local("x");

        // t := base + 0x40 with a native extend/shift modifier attached: not plain constant
        // arithmetic, so x := [t + 0] must stay.
        var add = new Instruction(0, OpCode.Add, t, baseLocal, Imm(0x40))
        {
            IntegerSource2Modifier = new IntegerSourceModifier(IntegerExtendKind.SignExtend32, 2),
        };
        var instructions = new List<Instruction>
        {
            add,
            new(1, OpCode.Move, x, new MemoryOperand(t, null, 0, 0)),
            new(2, OpCode.Return, x),
        };

        Assert.That(RunFold(instructions), Is.False);
        AssertFolded(MemoryOf(instructions[1], 1), t, 0);
    }

    [Test]
    public void CyclicDefinitionDoesNotHangOrFold()
    {
        var t = Local("t");
        var x = Local("x");

        // t := t + 8 on the same local object: a cycle the folder must refuse, not loop on.
        var instructions = new List<Instruction>
        {
            new(0, OpCode.Add, t, t, Imm(8)),
            new(1, OpCode.Move, x, new MemoryOperand(t, null, 0, 0)),
            new(2, OpCode.Return, x),
        };

        Assert.That(RunFold(instructions), Is.False);
        AssertFolded(MemoryOf(instructions[1], 1), t, 0);
    }

    [Test]
    public void FoldingEnablesFieldResolution()
    {
        Cpp2IlApi.ResetInternalState();
        TestGameLoader.LoadSimple2019Game();

        var app = Cpp2IlApi.CurrentAppContext!;
        var assembly = app.Assemblies[0];
        var systemValueType = app.GetAssemblyByName("mscorlib")!.GetTypeByFullName("System.ValueType")!;
        var snapshot = assembly.InjectType(
            "Cpp2IL.Core.Tests",
            "Snapshot",
            systemValueType,
            TypeAttributes.Public | TypeAttributes.Sealed | TypeAttributes.SequentialLayout);
        var owner = assembly.InjectType(
            "Cpp2IL.Core.Tests",
            "BalanceTopUpModel",
            app.SystemTypes.SystemObjectType,
            TypeAttributes.Public | TypeAttributes.Class);

        var root = owner.InjectFieldContext("<Snapshot>k__BackingField", snapshot, FieldAttributes.Private);
        root.Offset = 0x28;
        var leaf = snapshot.InjectFieldContext("LastGrantedRunId", app.SystemTypes.SystemInt32Type, FieldAttributes.Public);
        leaf.Offset = 0x10;

        var method = owner.InjectMethodContext(
            "Read",
            app.SystemTypes.SystemInt32Type,
            MethodAttributes.Public,
            []);
        var thisLocal = new LocalVariable("this", new Register(null, "x19"), owner) { IsThis = true };
        var scratch = new LocalVariable("scratch", new Register(null, "x8"));
        var result = new LocalVariable("result", new Register(null, "x1"));

        // scratch := this + 0x18; result := [scratch + 0x20]  - the hole-2 shape. On its own the
        // access resolves nothing; folded to [this + 0x38] it is the nested snapshot field.
        var load = new Instruction(1, OpCode.Move, result, new MemoryOperand(scratch, null, 0x20, 0));
        method.ControlFlowGraph = new ISILControlFlowGraph(new List<Instruction>
        {
            new(0, OpCode.Add, scratch, thisLocal, Imm(0x18)),
            load,
            new(2, OpCode.Return, result),
        });
        method.Locals = [thisLocal, scratch, result];
        method.ParameterLocals = [thisLocal];
        method.AnalysisWarnings = [];

        Assert.That(AddressArithmeticFolder.Run(method), Is.True);
        AssertFolded(MemoryOf(load, 1), thisLocal, 0x38);

        Assert.That(MetadataResolver.ResolveFieldOffsets(method), Is.True);

        var resolved = load.Operands[1] as FieldReference;
        Assert.That(resolved, Is.Not.Null);
        Assert.Multiple(() =>
        {
            Assert.That(resolved!.FieldPath, Is.EqualTo(new[] { root, leaf }));
            Assert.That(resolved.Local, Is.SameAs(thisLocal));
            Assert.That(resolved.Offset, Is.EqualTo(0x38));
        });
    }
}
