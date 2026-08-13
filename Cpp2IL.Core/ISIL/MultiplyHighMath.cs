namespace Cpp2IL.Core.ISIL;

internal static class MultiplyHighMath
{
    internal static ulong Unsigned(ulong left, ulong right)
    {
        var leftLow = (ulong)(uint)left;
        var leftHigh = left >> 32;
        var rightLow = (ulong)(uint)right;
        var rightHigh = right >> 32;

        var lowProduct = leftLow * rightLow;
        var crossLeft = leftLow * rightHigh;
        var crossRight = leftHigh * rightLow;
        var highProduct = leftHigh * rightHigh;
        var middle = (lowProduct >> 32) + (uint)crossLeft + (uint)crossRight;

        return unchecked(highProduct + (crossLeft >> 32) + (crossRight >> 32) + (middle >> 32));
    }

    internal static long Signed(long left, long right)
    {
        var leftBits = unchecked((ulong)left);
        var rightBits = unchecked((ulong)right);
        var high = Unsigned(leftBits, rightBits);
        high = unchecked(high - (leftBits >> 63) * rightBits);
        high = unchecked(high - (rightBits >> 63) * leftBits);
        return unchecked((long)high);
    }
}
