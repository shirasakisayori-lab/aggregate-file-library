using System.Buffers.Binary;

namespace FileLibrary.Core;

internal static class NaturalNameComparer
{
    public static int Compare(string? left, string? right)
    {
        if (left is null || right is null) return string.CompareOrdinal(left, right);
        int a = 0, b = 0, paddingOrder = 0;
        while (a < left.Length && b < right.Length)
        {
            if (!IsDigit(left[a]) || !IsDigit(right[b]))
            {
                int order = char.ToUpperInvariant(left[a++]).CompareTo(char.ToUpperInvariant(right[b++]));
                if (order != 0) return order;
                continue;
            }

            int aEnd = a, bEnd = b;
            while (aEnd < left.Length && IsDigit(left[aEnd])) aEnd++;
            while (bEnd < right.Length && IsDigit(right[bEnd])) bEnd++;
            int aFirst = a, bFirst = b;
            while (aFirst < aEnd && left[aFirst] == '0') aFirst++;
            while (bFirst < bEnd && right[bFirst] == '0') bFirst++;
            int orderByLength = (aEnd - aFirst).CompareTo(bEnd - bFirst);
            if (orderByLength != 0) return orderByLength;
            int orderByDigits = left.AsSpan(aFirst, aEnd - aFirst).SequenceCompareTo(right.AsSpan(bFirst, bEnd - bFirst));
            if (orderByDigits != 0) return orderByDigits;
            if (paddingOrder == 0) paddingOrder = (aEnd - a).CompareTo(bEnd - b);
            a = aEnd;
            b = bEnd;
        }
        int remainingOrder = (left.Length - a).CompareTo(right.Length - b);
        return remainingOrder != 0 ? remainingOrder : paddingOrder;
    }

    private static bool IsDigit(char value) => value is >= '0' and <= '9';

    // Bytewise SQLite ordering must match Compare, including its deferred zero-padding tie break.
    public static byte[] SortKey(string value)
    {
        int capacity = checked(value.Length * 12 + 1);
        Span<byte> key = value.Length <= 256 ? stackalloc byte[capacity] : new byte[capacity];
        Span<int> padding = value.Length <= 256 ? stackalloc int[value.Length] : new int[value.Length];
        int length = 0, paddingCount = 0;
        for (int i = 0; i < value.Length;)
        {
            char ch = char.ToUpperInvariant(value[i]);
            if (ch < 127) key[length++] = (byte)(ch + 1);
            else
            {
                key[length++] = (byte)(128 + (ch >> 10));
                key[length++] = (byte)((ch >> 5) & 31);
                key[length++] = (byte)(ch & 31);
            }
            if (!IsDigit(ch))
            {
                i++;
                continue;
            }

            // All numeric runs occupy the same position relative to non-digit characters.
            key[length - 1] = (byte)('0' + 1);
            int start = i;
            while (i < value.Length && value[i] == '0') i++;
            int firstDigit = i;
            while (i < value.Length && IsDigit(value[i])) i++;
            BinaryPrimitives.WriteInt32BigEndian(key[length..], i - firstDigit);
            length += sizeof(int);
            for (int digit = firstDigit; digit < i; digit++)
                key[length++] = (byte)value[digit];
            padding[paddingCount++] = i - start;
        }
        key[length++] = 0;
        foreach (int width in padding[..paddingCount])
        {
            BinaryPrimitives.WriteInt32BigEndian(key[length..], width);
            length += sizeof(int);
        }
        return key[..length].ToArray();
    }
}
