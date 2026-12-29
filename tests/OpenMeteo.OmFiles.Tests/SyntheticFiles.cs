using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace OpenMeteo.OmFiles.Tests;

/// <summary>Helpers for the test files that Open-Meteo's own encoder wrote from formulas, which the tests repeat (see TestDataScripts).</summary>
internal static class SyntheticFiles
{
    /// <summary>The values of a block, in row-major order, from a formula that takes a cell's row-major index in the whole array.</summary>
    public static float[] ExpectedBlock(OmVariable variable, Func<int, float> valueOf, ulong[] offset, ulong[] count)
    {
        var cells = new List<int> { 0 };
        for (var d = 0; d < count.Length; d++)
        {
            var (size, from, length) = ((int)variable.Dimensions[d], (int)offset[d], (int)count[d]);
            cells = cells.SelectMany(cell => Enumerable.Range(from, length).Select(i => cell * size + i)).ToList();
        }
        return cells.Select(valueOf).ToArray();
    }

    /// <summary>Compares bits, because ordinary comparison hides differences in NaN and -0.</summary>
    public static void AssertSameBits(float[] expected, float[] actual)
    {
        Assert.AreEqual(expected.Length, actual.Length);
        for (var i = 0; i < expected.Length; i++)
            Assert.AreEqual(BitConverter.SingleToUInt32Bits(expected[i]), BitConverter.SingleToUInt32Bits(actual[i]),
                $"value {i}: expected {expected[i]:R}, got {actual[i]:R}");
    }
}
