using System;
using System.Collections.Generic;
using System.Linq;
using AsmResolver.DotNet;
using AsmResolver.DotNet.Signatures;
using AsmResolver.PE.DotNet.Cil;
using AsmResolver.PE.DotNet.Metadata.Tables;
using Cpp2IL.Core.Graphs;
using Cpp2IL.Core.ISIL;
using Cpp2IL.Core.Model.Contexts;
using ReflectionMethodAttributes = System.Reflection.MethodAttributes;
using ReflectionTypeAttributes = System.Reflection.TypeAttributes;

namespace Cpp2IL.Core.Tests;

public class IlGeneratorTests
{
    [SetUp]
    public void Setup()
    {
        Cpp2IlApi.ResetInternalState();
        TestGameLoader.LoadSimple2019Game();
    }

    [Test]
    public void StaticCall_DoesNotLoadMethodInfoOperand()
    {
        var appContext = Cpp2IlApi.CurrentAppContext!;
        var systemObject = appContext.SystemTypes.SystemObjectType;
        var systemVoid = appContext.SystemTypes.SystemVoidType;
        var systemInt = appContext.SystemTypes.SystemInt32Type;

        var callerContext = new InjectedMethodAnalysisContext(
            systemObject,
            "Caller",
            systemVoid,
            ReflectionMethodAttributes.Public | ReflectionMethodAttributes.Static,
            []);

        var targetContext = new InjectedMethodAnalysisContext(
            systemObject,
            "TargetStatic",
            systemVoid,
            ReflectionMethodAttributes.Public | ReflectionMethodAttributes.Static,
            [systemInt, systemInt]);

        var x = new LocalVariable("x", new Register(null, "x"));
        var y = new LocalVariable("y", new Register(null, "y"));

        var instructions = new List<Instruction>
        {
            
            new(0, OpCode.Move, x, Imm(5)),
            new(1, OpCode.Move, y, Imm(10)),
            // Operand layout: target, arg0, arg1, trailing-non-parameter.
            new(2, OpCode.CallVoid, targetContext, x, y, Imm(999)),
            new(3, OpCode.Return),
        };

        callerContext.ControlFlowGraph = new ISILControlFlowGraph(instructions);
        callerContext.Locals = [x, y];
        callerContext.ParameterLocals = [];
        callerContext.AnalysisWarnings = [];

        var module = new ModuleDefinition("Test.dll", new AssemblyReference("mscorlib", new Version(4, 0, 0, 0)));
        var typeDef = new TypeDefinition("Cpp2IL.Core.Tests", "IlGeneratorTestType", TypeAttributes.Class | TypeAttributes.Public);
        module.TopLevelTypes.Add(typeDef);

        var callerMethodDef = new MethodDefinition("Caller", MethodAttributes.Public | MethodAttributes.Static,
            MethodSignature.CreateStatic(module.CorLibTypeFactory.Void));
        typeDef.Methods.Add(callerMethodDef);

        var targetMethodDef = new MethodDefinition("TargetStatic", MethodAttributes.Public | MethodAttributes.Static,
            MethodSignature.CreateStatic(module.CorLibTypeFactory.Void,
                [module.CorLibTypeFactory.Int32, module.CorLibTypeFactory.Int32]));
        typeDef.Methods.Add(targetMethodDef);
        targetContext.PutExtraData("AsmResolverMethod", targetMethodDef);

        IlGenerator.GenerateIl(callerContext, callerMethodDef);

        var il = callerMethodDef.CilMethodBody!.Instructions;

        Assert.That(il.Any(i => i.OpCode == CilOpCodes.Call), Is.True, "expected generated method to contain a call");
        Assert.That(il.Any(i => i.Operand is int intOperand && intOperand == 999), Is.False,
            "trailing non-parameter operand must not be emitted as a call argument");
        Assert.That(il.Count(i => i.OpCode == CilOpCodes.Ldloc), Is.EqualTo(2),
            "expected exactly two Ldloc instructions for the two parameters of the target method");
    }

    [Test]
    public void InterfaceCall_EmitsCallvirt()
    {
        var app = Cpp2IlApi.CurrentAppContext!;
        var assembly = app.Assemblies[0];
        var interfaceContext = assembly.InjectType(
            "Cpp2IL.Core.Tests",
            "ITestInterface",
            null,
            ReflectionTypeAttributes.Public | ReflectionTypeAttributes.Interface | ReflectionTypeAttributes.Abstract);
        var targetContext = new InjectedMethodAnalysisContext(
            interfaceContext,
            "Invoke",
            app.SystemTypes.SystemVoidType,
            ReflectionMethodAttributes.Public | ReflectionMethodAttributes.Abstract | ReflectionMethodAttributes.Virtual,
            []);
        var callerContext = new InjectedMethodAnalysisContext(
            app.SystemTypes.SystemObjectType,
            "Caller",
            app.SystemTypes.SystemVoidType,
            ReflectionMethodAttributes.Public | ReflectionMethodAttributes.Static,
            []);
        var receiver = new LocalVariable("receiver", new Register(null, "X0"), interfaceContext);
        callerContext.ControlFlowGraph = new ISILControlFlowGraph(
        [
            new Instruction(0, OpCode.CallVoid, targetContext, receiver),
            new Instruction(1, OpCode.Return),
        ]);
        callerContext.Locals = [receiver];
        callerContext.ParameterLocals = [receiver];
        callerContext.AnalysisWarnings = [];

        var module = new ModuleDefinition("InterfaceCallTest.dll", new AssemblyReference("mscorlib", new Version(4, 0, 0, 0)));
        var interfaceDefinition = new TypeDefinition(
            "Cpp2IL.Core.Tests",
            "ITestInterface",
            TypeAttributes.Public | TypeAttributes.Interface | TypeAttributes.Abstract);
        module.TopLevelTypes.Add(interfaceDefinition);
        var targetDefinition = new MethodDefinition(
            "Invoke",
            MethodAttributes.Public | MethodAttributes.Abstract | MethodAttributes.Virtual | MethodAttributes.NewSlot,
            MethodSignature.CreateInstance(module.CorLibTypeFactory.Void));
        interfaceDefinition.Methods.Add(targetDefinition);
        targetContext.PutExtraData("AsmResolverMethod", targetDefinition);
        interfaceContext.PutExtraData("AsmResolverType", interfaceDefinition);

        var host = new TypeDefinition("Cpp2IL.Core.Tests", "Host", TypeAttributes.Public | TypeAttributes.Class);
        module.TopLevelTypes.Add(host);
        var callerDefinition = new MethodDefinition(
            "Caller",
            MethodAttributes.Public | MethodAttributes.Static,
            MethodSignature.CreateStatic(module.CorLibTypeFactory.Void));
        host.Methods.Add(callerDefinition);

        IlGenerator.GenerateIl(callerContext, callerDefinition);

        var il = callerDefinition.CilMethodBody!.Instructions;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(il.Any(i => i.OpCode == CilOpCodes.Callvirt), Is.True);
            Assert.That(il.Any(i => i.OpCode == CilOpCodes.Call), Is.False);
        }
    }

    [Test]
    public void RecoveredClassVirtualDispatch_EmitsCallvirt()
    {
        var app = Cpp2IlApi.CurrentAppContext!;
        var assembly = app.Assemblies[0];
        var virtualType = assembly.InjectType(
            "Cpp2IL.Core.Tests",
            "VirtualType",
            app.SystemTypes.SystemObjectType,
            ReflectionTypeAttributes.Public | ReflectionTypeAttributes.Class);
        var targetContext = new InjectedMethodAnalysisContext(
            virtualType,
            "VirtualTarget",
            app.SystemTypes.SystemVoidType,
            ReflectionMethodAttributes.Public | ReflectionMethodAttributes.Virtual,
            []);
        var callerContext = new InjectedMethodAnalysisContext(
            app.SystemTypes.SystemObjectType,
            "Caller",
            app.SystemTypes.SystemVoidType,
            ReflectionMethodAttributes.Public | ReflectionMethodAttributes.Static,
            []);
        var receiver = new LocalVariable("receiver", new Register(null, "X0"), virtualType);
        var dispatch = new Instruction(0, OpCode.CallVoid, targetContext, receiver)
        {
            IsVirtualDispatch = true,
        };
        callerContext.ControlFlowGraph = new ISILControlFlowGraph([dispatch, new Instruction(1, OpCode.Return)]);
        callerContext.Locals = [receiver];
        callerContext.ParameterLocals = [receiver];
        callerContext.AnalysisWarnings = [];

        var module = new ModuleDefinition("ClassVirtualCallTest.dll", new AssemblyReference("mscorlib", new Version(4, 0, 0, 0)));
        var host = new TypeDefinition("Cpp2IL.Core.Tests", "Host", TypeAttributes.Public | TypeAttributes.Class);
        module.TopLevelTypes.Add(host);
        virtualType.PutExtraData("AsmResolverType", host);
        var targetDefinition = new MethodDefinition(
            "VirtualTarget",
            MethodAttributes.Public | MethodAttributes.Virtual | MethodAttributes.NewSlot,
            MethodSignature.CreateInstance(module.CorLibTypeFactory.Void));
        host.Methods.Add(targetDefinition);
        targetContext.PutExtraData("AsmResolverMethod", targetDefinition);
        var callerDefinition = new MethodDefinition(
            "Caller",
            MethodAttributes.Public | MethodAttributes.Static,
            MethodSignature.CreateStatic(module.CorLibTypeFactory.Void));
        host.Methods.Add(callerDefinition);

        IlGenerator.GenerateIl(callerContext, callerDefinition);

        var il = callerDefinition.CilMethodBody!.Instructions;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(il.Any(i => i.OpCode == CilOpCodes.Callvirt), Is.True);
            Assert.That(il.Any(i => i.OpCode == CilOpCodes.Call), Is.False);
        }
    }

    [Test]
    public void ExtendedIntegerAdd_EmitsSignExtendAndShift()
    {
        var app = Cpp2IlApi.CurrentAppContext!;
        var caller = new InjectedMethodAnalysisContext(
            app.SystemTypes.SystemObjectType,
            "ExtendedAdd",
            app.SystemTypes.SystemVoidType,
            ReflectionMethodAttributes.Public | ReflectionMethodAttributes.Static,
            []);
        var left = new LocalVariable("left", new Register(null, "X1"));
        var right = new LocalVariable("right", new Register(null, "X2"));
        var result = new LocalVariable("result", new Register(null, "X0"));
        var add = new Instruction(0, OpCode.Add, result, left, right)
        {
            IntegerSource2Modifier = new(IntegerExtendKind.SignExtend32, 4),
        };
        caller.ControlFlowGraph = new ISILControlFlowGraph([add, new Instruction(1, OpCode.Return)]);
        caller.Locals = [left, right, result];
        caller.ParameterLocals = [];
        caller.AnalysisWarnings = [];

        var module = new ModuleDefinition("ExtendedAddTest.dll", new AssemblyReference("mscorlib", new Version(4, 0, 0, 0)));
        var host = new TypeDefinition("Cpp2IL.Core.Tests", "Host", TypeAttributes.Public | TypeAttributes.Class);
        module.TopLevelTypes.Add(host);
        var method = new MethodDefinition(
            "ExtendedAdd",
            MethodAttributes.Public | MethodAttributes.Static,
            MethodSignature.CreateStatic(module.CorLibTypeFactory.Void));
        host.Methods.Add(method);

        IlGenerator.GenerateIl(caller, method);

        var opcodes = method.CilMethodBody!.Instructions.Select(i => i.OpCode).ToArray();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(opcodes, Does.Contain(CilOpCodes.Conv_I4));
            Assert.That(opcodes, Does.Contain(CilOpCodes.Conv_I8));
            Assert.That(opcodes, Does.Contain(CilOpCodes.Shl));
            Assert.That(opcodes, Does.Contain(CilOpCodes.Add));
        }
    }
}
