namespace Cpp2IL.Core.ISIL;

public enum IntegerExtendKind
{
    SignExtend32,
    ZeroExtend32,
}

public readonly record struct IntegerSourceModifier(IntegerExtendKind Extend, int Shift);
