using System;
using System.Linq;
using Cpp2IL.Core.Analysis;
using Cpp2IL.Core.Graphs;
using Cpp2IL.Core.InstructionSets;
using Cpp2IL.Core.ISIL;
using Cpp2IL.Core.Model.Contexts;
using Disarm;
using Disarm.InternalDisassembly;

namespace Cpp2IL.Core.Tests.Isil;

public class Arm64IntegerModifierTests
{
    private MethodAnalysisContext _context = null!;

    [SetUp]
    public void Setup()
    {
        Cpp2IlApi.ResetInternalState();
        var app = TestGameLoader.LoadSimple2019Game();
        _context = app.SystemTypes.SystemObjectType.GetMethod("ToString")!;
    }

    [Test]
    public void AddWithSxtwShiftPreservesExactSourceModifier()
    {
        // ADD X8, X8, W9, SXTW #4 -- taken from the interface-vtable join fixture.
        var instruction = Disassembler.Disassemble(
            Convert.FromHexString("08D1298B"), 0,
            new Disassembler.Options(true, true, false)).Single();

        var converted = new NewArmV8InstructionSet().GetIsilFromInstruction(instruction, _context);

        Assert.That(converted, Has.Count.EqualTo(1));
        Assert.That(converted[0].OpCode, Is.EqualTo(OpCode.Add));
        Assert.That(converted[0].IntegerSource2Modifier,
            Is.EqualTo(new IntegerSourceModifier(IntegerExtendKind.SignExtend32, 4)));
    }

    [Test]
    public void PlainRegisterAddHasNoExtendedSourceModifier()
    {
        // ADD X0, X1, X2
        var instruction = Disassembler.Disassemble(
            Convert.FromHexString("2000028B"), 0,
            new Disassembler.Options(true, true, false)).Single();

        var converted = new NewArmV8InstructionSet().GetIsilFromInstruction(instruction, _context);

        Assert.That(converted, Has.Count.EqualTo(1));
        Assert.That(converted[0].OpCode, Is.EqualTo(OpCode.Add));
        Assert.That(converted[0].IntegerSource2Modifier, Is.Null);
    }

    [Test]
    public void ConstantFolderDoesNotDropIntegerSourceModifierAsAddIdentity()
    {
        var destination = new Register(null, "X0");
        var source = new Register(null, "X1");
        var add = new Instruction(0, OpCode.Add, destination, new Immediate(0), source)
        {
            IntegerSource2Modifier = new(IntegerExtendKind.SignExtend32, 4),
        };
        var graph = new ISILControlFlowGraph([add, new Instruction(1, OpCode.Return, destination)]);

        ConstantFolder.Run(graph);

        Assert.That(add.OpCode, Is.EqualTo(OpCode.Add));
        Assert.That(add.IntegerSource2Modifier,
            Is.EqualTo(new IntegerSourceModifier(IntegerExtendKind.SignExtend32, 4)));
    }

    [Test]
    public void BranchRegisterPreservesIndirectTailDispatchAndRawArm64Payload()
    {
        // BR X9 -- the terminal ARM64 form used by virtual/delegate tail dispatch.
        var instruction = Disassembler.Disassemble(
            Convert.FromHexString("20011FD6"), 0,
            new Disassembler.Options(true, true, false)).Single();

        var instructionSet = new NewArmV8InstructionSet();
        var converted = instructionSet.GetIsilFromInstruction(instruction, _context);

        Assert.That(converted, Has.Count.EqualTo(1));
        Assert.That(converted[0].OpCode, Is.EqualTo(OpCode.IndirectJump));
        Assert.That(converted[0].Operands[0], Is.EqualTo(new Register(null, "X9")));
        Assert.That(instructionSet.CallingConventionResolver!
            .HasRawArgumentLayout(converted[0], _context.AppContext), Is.True);
    }
}
