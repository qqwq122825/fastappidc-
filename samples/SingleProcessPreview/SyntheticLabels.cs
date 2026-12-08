using System.Globalization;

namespace SingleProcessPreview;

// An immutable mapping for display only. Each half of a packed value contains a sentinel
// digit followed by 1–8 decimal digits, preserving leading zeroes. No input strings survive.
internal sealed class SyntheticLabels
{
    internal const int Limit = 10_000_000;
    private const int PageBits = 12;
    private const int PageRows = 1 << PageBits;
    private readonly ulong[][] pages;

    private SyntheticLabels(ulong[][] pages, int count) => (this.pages, Count) = (pages, count);

    internal int Count { get; }

    internal const int SearchBlockSize = PageRows;

    // Search one aligned page of numeric tags in descending source order. Strip no
    // leading zeroes: the sentinel digit is part of the comparison. No decoded strings.
    internal int MatchingRows(uint account, int first, int last, Span<int> ordinals)
    {
        var page = pages[(first - 1) >> PageBits];
        int count = 0;
        for (int offset = last - first; offset >= 0; offset--)
            if ((uint)(page[offset] >> 32) == account) ordinals[count++] = first + offset;
        return count;
    }
    internal string Account(int oneBasedRow) => Format("demo", (uint)(Get(oneBasedRow) >> 32));
    internal string Password(int oneBasedRow) => Format("mock", (uint)Get(oneBasedRow));

    private ulong Get(int oneBasedRow)
    {
        if (oneBasedRow < 1 || oneBasedRow > Count) throw new ArgumentOutOfRangeException(nameof(oneBasedRow));
        int i = oneBasedRow - 1;
        return pages[i >> PageBits][i & (PageRows - 1)];
    }

    private static string Format(string prefix, uint encoded)
    {
        Span<char> digits = stackalloc char[10];
        if (!encoded.TryFormat(digits, out int length, provider: CultureInfo.InvariantCulture))
            throw new InvalidOperationException();
        return string.Concat(prefix.AsSpan(), digits.Slice(1, length - 1));
    }

    // Emit one re-importable ASCII pair into a caller-owned 29-byte buffer. No strings
    // are allocated while exporting millions of rows. Ordinal fixtures use D8 row numbers.
    internal static int WritePair(SyntheticLabels? labels, int row, Span<byte> target)
    {
        if (target.Length < 29) throw new ArgumentException(nameof(target));
        ulong packed;
        if (labels is null)
        {
            if (row is < 1 or > Limit) throw new ArgumentOutOfRangeException(nameof(row));
            uint d8 = (uint)(100_000_000 + row);
            packed = ((ulong)d8 << 32) | d8;
        }
        else packed = labels.Get(row);
        "demo"u8.CopyTo(target);
        int at = 4 + Digits((uint)(packed >> 32), target[4..]);
        "----mock"u8.CopyTo(target[at..]);
        at += 8;
        at += Digits((uint)packed, target[at..]);
        target[at++] = (byte)'\n';
        return at;

        static int Digits(uint value, Span<byte> dest)
        {
            // Decode until the leading 1 sentinel. Zeros after the sentinel are digits.
            int i = 0;
            while (value > 1)
            {
                dest[i++] = (byte)('0' + value % 10);
                value /= 10;
            }
            dest[..i].Reverse();
            return i;
        }
    }

    internal sealed class Builder
    {
        private readonly List<ulong[]> pages = [];
        internal int Count { get; private set; }

        // Inputs are produced only by the strict ASCII demo/mock parser.
        internal void Add(uint account, uint password)
        {
            if (Count == Limit) throw new InvalidDataException("合成样例最多允许 1,000 万条记录。");
            int offset = Count & (PageRows - 1);
            if (offset == 0) pages.Add(new ulong[PageRows]);
            pages[^1][offset] = ((ulong)account << 32) | password;
            Count++;
        }

        internal SyntheticLabels Finish() => new(pages.ToArray(), Count);
    }
}
