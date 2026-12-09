using System.Collections.Generic;
using System.Linq;
using Cpp2IL.Core.ISIL;
using Cpp2IL.Core.Model.Contexts;
using LibCpp2IL.BinaryStructures;

namespace Cpp2IL.Core.Utils;

// integer args in X0-X7, fp args in V0-V7 (independent counters), rest on the stack.
// Oversized struct returns go via a pointer in X8, which is not an argument register.
public class Arm64CallingConventionResolver : BaseCallingConventionResolver
{
    private const int PtrSize = 8;

    private static readonly string[] IntegerRegisters = ["X0", "X1", "X2", "X3", "X4", "X5", "X6", "X7"];
    private static readonly string[] FloatRegisters = ["V0", "V1", "V2", "V3", "V4", "V5", "V6", "V7"];

    public override Register ReturnRegister(MethodAnalysisContext ctx)
        => new(null, IsFloatingPoint(ctx.ReturnType) ? "V0" : "X0");

    public override Register? HiddenReturnBufferRegister(MethodAnalysisContext ctx)
        => ReturnsViaHiddenBuffer(ctx) ? new Register(null, "X8") : null;

    public override bool ReturnsViaHiddenBuffer(MethodAnalysisContext ctx)
    {
        if (ctx.IsVoid)
            return false;

        var returnType = ctx.ReturnType;
        if (!returnType.IsValueType || IsFloatingPoint(returnType))
            return false;

        var size = TypeSizes.UnboxedSize(returnType, PtrSize);
        if (size == 0)
            return false; // unknown size (e.g. generic), assume a register return

        return size > 16;
    }

    protected override (string[] Integer, string[] Float) RawRegisters(ApplicationAnalysisContext app)
        => (IntegerRegisters, FloatRegisters);

    /// <summary>
    /// A homogeneous float aggregate takes one V register per element, so a <c>Vector3</c> argument
    /// occupies V0..V2 and the arguments after it are shifted by two registers. Emitting a single
    /// integer slot for it makes every following argument read from the wrong register.
    /// </summary>
    protected override void AddParameterSlots(List<(bool IsFloat, bool Emit)> slots, TypeAnalysisContext? type, bool emit)
    {
        var elements = type == null ? 0 : HomogeneousFloatAggregate.Count(type);

        if (elements == 0)
        {
            base.AddParameterSlots(slots, type, emit);
            return;
        }

        for (var i = 0; i < elements; i++)
            slots.Add((true, emit && i == 0));
    }

    protected override bool HiddenBufferConsumesArgumentSlot => false;

    protected override int IntegerRegisterCount(ParameterAnalysisContext par)
    {
        TypeAnalysisContext type = par.ParameterType;
        if (IsFloatingPoint(type) || TryGetHomogeneousFloatingAggregate(type, out _, out _))
        {
            return 0;
        }

        long size = TypeSizes.UnboxedSize(type, PtrSize);
        return type.IsValueType && size is > 8 and <= 16 ? 2 : 1;
    }

    protected override int FloatingPointRegisterCount(ParameterAnalysisContext par)
    {
        TypeAnalysisContext type = par.ParameterType;
        if (IsFloatingPoint(type))
        {
            return 1;
        }

        return TryGetHomogeneousFloatingAggregate(type, out _, out int memberCount) ? memberCount : 0;
    }

    protected override bool RequiresEvenIntegerRegister(ParameterAnalysisContext par)
    {
        TypeAnalysisContext type = par.ParameterType;
        return type.IsValueType
               && TypeSizes.UnboxedSize(type, PtrSize) is > 8 and <= 16
               && NaturalAlignment(type) >= 16;
    }

    public override IOperand[] ResolveForManaged(MethodAnalysisContext ctx)
    {
        List<IOperand> args = new();

        int integer = 0;
        int floating = 0;
        int stack = 0;

        void AddParameter(ParameterAnalysisContext? par)
        {
            int integerCount = par == null ? 1 : IntegerRegisterCount(par);
            int floatingCount = par == null ? 0 : FloatingPointRegisterCount(par);

            if (par != null && RequiresEvenIntegerRegister(par) && (integer & 1) != 0)
            {
                integer++;
            }

            if (floatingCount > 0)
            {
                if (floating + floatingCount <= FloatRegisters.Length)
                {
                    args.Add(new Register(null, FloatRegisters[floating]));
                    floating += floatingCount;
                    return;
                }

                floating = FloatRegisters.Length;
            }
            else if (integer + integerCount <= IntegerRegisters.Length)
            {
                args.Add(new Register(null, IntegerRegisters[integer]));
                integer += integerCount;
                return;
            }
            else
            {
                integer = IntegerRegisters.Length;
            }

            args.Add(new StackOffset(stack));
            long size = par == null ? PtrSize : TypeSizes.UnboxedSize(par.ParameterType, PtrSize);
            if (par != null && floatingCount == 0 && par.ParameterType.IsValueType && size > 16)
            {
                size = PtrSize;
            }
            stack += (int)System.Math.Max(PtrSize, (size + PtrSize - 1) & -PtrSize);
        }

        if (!ctx.IsStatic)
        {
            AddParameter(null);
        }

        foreach (ParameterAnalysisContext par in ctx.Parameters)
        {
            AddParameter(par);
        }

        AddParameter(null); // The MethodInfo argument

        return args.ToArray();
    }

    private static bool TryGetHomogeneousFloatingAggregate(TypeAnalysisContext type, out TypeAnalysisContext? elementType, out int memberCount)
    {
        elementType = null;
        memberCount = 0;

        if (!type.IsValueType || type.Type != Il2CppTypeEnum.IL2CPP_TYPE_VALUETYPE || IsFloatingPoint(type))
        {
            return false;
        }

        List<FieldAnalysisContext> fields = type.Fields.Where(field => !field.IsStatic).ToList();
        if (fields.Count == 0)
        {
            return false;
        }

        foreach (FieldAnalysisContext field in fields)
        {
            TypeAnalysisContext fieldType = field.FieldType;
            TypeAnalysisContext? fieldElementType;
            int fieldMemberCount;
            if (IsFloatingPoint(fieldType))
            {
                fieldElementType = fieldType;
                fieldMemberCount = 1;
            }
            else if (!TryGetHomogeneousFloatingAggregate(fieldType, out fieldElementType, out fieldMemberCount))
            {
                return false;
            }

            if (elementType != null && elementType != fieldElementType)
            {
                return false;
            }

            elementType = fieldElementType;
            memberCount += fieldMemberCount;
            if (memberCount > 4)
            {
                return false;
            }
        }

        return memberCount > 0;
    }

    private static long NaturalAlignment(TypeAnalysisContext type)
    {
        if (!type.IsValueType)
        {
            return PtrSize;
        }

        FieldAnalysisContext? underlying = type.Fields.FirstOrDefault(field => !field.IsStatic);
        if (type.IsEnumType && underlying != null)
        {
            return NaturalAlignment(underlying.FieldType);
        }

        long primitiveSize = TypeSizes.UnboxedSize(type, PtrSize);
        if (type.Type != Il2CppTypeEnum.IL2CPP_TYPE_VALUETYPE)
        {
            return System.Math.Min(primitiveSize, 16);
        }

        if (type.Fields.All(field => field.IsStatic))
        {
            return System.Math.Min(primitiveSize, 16);
        }

        long alignment = 1;
        foreach (FieldAnalysisContext field in type.Fields.Where(field => !field.IsStatic))
        {
            alignment = System.Math.Max(alignment, NaturalAlignment(field.FieldType));
        }

        uint packingSize = type.Definition?.PackingSize ?? 0;
        return packingSize > 0 ? System.Math.Min(alignment, packingSize) : alignment;
    }
}
