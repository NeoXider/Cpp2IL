using System.Collections.Generic;
using System.Linq;
using Cpp2IL.Core.ISIL;
using Cpp2IL.Core.Model.Contexts;

namespace Cpp2IL.Core.Utils;

public abstract class BaseCallingConventionResolver
{
    public static bool IsFloatingPoint(TypeAnalysisContext type)
        => type == type.AppContext.SystemTypes.SystemSingleType || type == type.AppContext.SystemTypes.SystemDoubleType;

    protected static bool IsFloatingPoint(ParameterAnalysisContext par) => IsFloatingPoint(par.ParameterType);

    protected virtual int IntegerRegisterCount(ParameterAnalysisContext par) => IsFloatingPoint(par) ? 0 : 1;

    protected virtual int FloatingPointRegisterCount(ParameterAnalysisContext par) => IsFloatingPoint(par) ? 1 : 0;

    protected virtual bool RequiresEvenIntegerRegister(ParameterAnalysisContext par) => false;

    public abstract Register ReturnRegister(MethodAnalysisContext ctx);

    public abstract bool ReturnsViaHiddenBuffer(MethodAnalysisContext ctx);

    public abstract Register? HiddenReturnBufferRegister(MethodAnalysisContext ctx);

    public abstract IOperand[] ResolveForManaged(MethodAnalysisContext ctx);

    protected abstract (string[] Integer, string[] Float) RawRegisters(ApplicationAnalysisContext app);

    /// <summary>
    /// How many argument slots a parameter occupies and which register file each one takes.
    /// One slot per parameter for most ABIs, but a homogeneous float aggregate spans one SIMD
    /// register per element (see <see cref="HomogeneousFloatAggregate"/>). <paramref name="emit"/>
    /// marks the slot that carries the value itself; the extra slots of an aggregate are consumed
    /// without contributing an operand, because a call still has one argument there.
    /// </summary>
    protected virtual void AddParameterSlots(List<(bool IsFloat, bool Emit)> slots, TypeAnalysisContext? type, bool emit)
        => slots.Add((type != null && IsFloatingPoint(type), emit));

    // MSVC style: argument slot n is integer register n or float register n, not both
    protected virtual bool UsesShadowedArgumentSlots(ApplicationAnalysisContext app) => false;

    // false when the return buffer pointer lives outside the argument registers (e.g. arm64 uses x8)
    protected virtual bool HiddenBufferConsumesArgumentSlot => true;

    public IOperand[] ResolveForUnmanaged(ApplicationAnalysisContext app, ulong target)
    {
        // We don't know the callee's signature, so preserve every argument register.

        var (integerRegisters, floatRegisters) = RawRegisters(app);
        return integerRegisters.Concat(floatRegisters).Select(name => (IOperand)new Register(null, name)).ToArray();
    }

    public bool HasRawArgumentLayout(Instruction call, ApplicationAnalysisContext app)
    {
        var (integerRegisters, floatRegisters) = RawRegisters(app);
        var argBase = ArgBase(call);

        if (call.Operands.Count != argBase + integerRegisters.Length + floatRegisters.Length)
            return false;

        for (var i = 0; i < integerRegisters.Length; i++)
            if (RegisterName(call.Operands[argBase + i]) != integerRegisters[i])
                return false;

        for (var i = 0; i < floatRegisters.Length; i++)
            if (RegisterName(call.Operands[argBase + integerRegisters.Length + i]) != floatRegisters[i])
                return false;

        return true;
    }

    // TODO Fix handling of params on the stack here
    public void RemapRawArguments(Instruction call, MethodAnalysisContext resolved)
    {
        var app = resolved.AppContext;

        if (!HasRawArgumentLayout(call, app))
            return;

        var (integerRegisters, floatRegisters) = RawRegisters(app);
        var argBase = ArgBase(call);

        List<(int IntegerCount, int FloatingCount, bool AlignIntegerToEven, bool Emit)> slots = new();
        if (ReturnsViaHiddenBuffer(resolved) && HiddenBufferConsumesArgumentSlot)
        {
            slots.Add((1, 0, false, false));
        }
        if (!resolved.IsStatic)
        {
            slots.Add((1, 0, false, true));
        }
        foreach (ParameterAnalysisContext parameter in resolved.Parameters)
        {
            slots.Add((IntegerRegisterCount(parameter), FloatingPointRegisterCount(parameter), RequiresEvenIntegerRegister(parameter), true));
        }
        slots.Add((1, 0, false, true)); // the MethodInfo argument

        var operands = new List<IOperand>(argBase + slots.Count);
        for (var i = 0; i < argBase; i++)
            operands.Add(call.Operands[i]);

        if (UsesShadowedArgumentSlots(app))
        {
            for (var slot = 0; slot < slots.Count && slot < integerRegisters.Length; slot++)
                if (slots[slot].Emit)
                    operands.Add(call.Operands[argBase + (slots[slot].FloatingCount > 0 ? integerRegisters.Length + slot : slot)]);
        }
        else
        {
            // independent integer/float counters
            var (integer, floating) = (0, 0);

            foreach ((int integerCount, int floatingCount, bool alignIntegerToEven, bool emit) in slots)
            {
                if (alignIntegerToEven && (integer & 1) != 0)
                {
                    integer++;
                }

                if (floatingCount > 0 && floating + floatingCount > floatRegisters.Length
                    || integerCount > 0 && integer + integerCount > integerRegisters.Length)
                {
                    break;
                }

                IOperand operand = floatingCount > 0
                    ? call.Operands[argBase + integerRegisters.Length + floating]
                    : call.Operands[argBase + integer];
                floating += floatingCount;
                integer += integerCount;
                if (emit)
                {
                    operands.Add(operand);
                }
            }
        }

        call.SetOperands(operands);
    }

    protected static int ArgBase(Instruction call) => call.OpCode is OpCode.CallVoid ? 1 : 2;

    private static string? RegisterName(IOperand operand) => operand switch
    {
        Register register => register.Name,
        LocalVariable { Register.Name: var name } => name,
        _ => null
    };
}
