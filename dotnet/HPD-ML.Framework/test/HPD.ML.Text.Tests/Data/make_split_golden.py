"""Writes split_golden.txt: texts, and how the regular expressions of the four split rules cut them.

Run with `pip install regex` done: python make_split_golden.py

Each line has five fields split by tabs: the text, with everything but plain ASCII written as \\uXXXX per UTF-16 unit,
then for gpt2, cl100k, o200k and Llama 3 the lengths of the pieces in UTF-16 units.
"""
import os
import random

import regex

# The first three as in tiktoken_ext/openai_public.py (r50k_pat_str, cl100k_base, o200k_base), the last as Meta
# published it for Llama 3.
PATTERNS = [
    r"""'(?:[sdmt]|ll|ve|re)| ?\p{L}++| ?\p{N}++| ?[^\s\p{L}\p{N}]++|\s++$|\s+(?!\S)|\s""",
    r"""'(?i:[sdmt]|ll|ve|re)|[^\r\n\p{L}\p{N}]?+\p{L}++|\p{N}{1,3}+| ?[^\s\p{L}\p{N}]++[\r\n]*+|\s++$|\s*[\r\n]|\s+(?!\S)|\s""",
    "|".join(
        [
            r"""[^\r\n\p{L}\p{N}]?[\p{Lu}\p{Lt}\p{Lm}\p{Lo}\p{M}]*[\p{Ll}\p{Lm}\p{Lo}\p{M}]+(?i:'s|'t|'re|'ve|'m|'ll|'d)?""",
            r"""[^\r\n\p{L}\p{N}]?[\p{Lu}\p{Lt}\p{Lm}\p{Lo}\p{M}]+[\p{Ll}\p{Lm}\p{Lo}\p{M}]*(?i:'s|'t|'re|'ve|'m|'ll|'d)?""",
            r"""\p{N}{1,3}""",
            r""" ?[^\s\p{L}\p{N}]+[\r\n/]*""",
            r"""\s*[\r\n]+""",
            r"""\s+(?!\S)""",
            r"""\s+""",
        ]
    ),
    r"""(?i:'s|'t|'re|'ve|'m|'ll|'d)|[^\r\n\p{L}\p{N}]?\p{L}+|\p{N}{1,3}| ?[^\s\p{L}\p{N}]+[\r\n]*|\s*[\r\n]+|\s+(?!\S)|\s+""",
]
COMPILED = [regex.compile(p) for p in PATTERNS]

# Only characters that have been in Unicode for long, so that every version of its tables agrees on them.
POOLS = [
    # Latin and other letters with two cases, some above U+FFFF.
    "abdelmrstvxABDELMRSTVXZ\u00e9\u00df\u00c9\u0130\u0131\u017f\u212a\u03a9\u03c9\u0416\u0436\u0531\u0561\U00010400\U00010428\U0001d400\U0001d41a",
    # Titlecase, modifier and caseless letters.
    "\u01c5\u1f88\u02b0\u02bc\u3005\u30fc\u05d0\u0627\u0915\u0e01\u3042\u30a2\u4e2d\uac00\u12a0\U00020000\U00020001\U0001e900\U0002a700\U00013000",
    # Marks.
    "\u0301\u0308\u093e\u0903\u094d\u20dd\ufe0f\u0e31\U000e0100\U0001d165",
    # Numbers.
    "0123456789\u00b2\u00bd\u0663\u096b\u2160\u3007\u2460\U0001d7ce\U00010107\U0001f100",
    # Punctuation, symbols, emoji, controls that are not white space, and the replacement character.
    "!\"#$%&()*+,-./:;<=>?@[\\]^_`{|}~\u2019\u2018\u00bf\u3002\uff01\u20ac\u2192\U0001f600\U0001f44d\U0001f3fd\u200d\u200b\u180e\ufeff\x00\x1b\x1c\x1f\x7f\ufffd\U000e0001\U0010fffd",
    # White space: all of it.
    "\t\n\x0b\x0c\r \x85\xa0\u1680\u2000\u2001\u2002\u2003\u2004\u2005\u2006\u2007\u2008\u2009\u200a\u2028\u2029\u202f\u205f\u3000",
    # Halves of surrogate pairs.
    "\ud800\udbff\udc00\udfff",
]
# Put in as they are, to meet the special cases often.
SNIPPETS = [
    "'", "'s", "'S", "'\u017f", "'d", "'m", "'t", "'ll", "'LL", "'lL", "'ve", "'VE", "'re", "'Re", "'l", "'v", "'r", "''",
    " ", "  ", "    ", "\n", "\r\n", "\n\n", " \n ", " '", " !", "!\n/", "//", "/\r/", " \u0301", "\u0301A", "\u0301Ab",
    "AB", "Ab", "aB", "\u02b0AB", "\u4e2dAB", "1234567", "  x", "\t\tx", " 12", " ab", "HTTPServer",
]
WEIGHTS = [6, 3, 2, 2, 4, 3, 0.4]

# Cases worth having whatever chance brings.
FIXED = [
    "", "a", " ", "\n", "Hello, world!", "I'm sure you'Ll've SEEN it'\u017f", "ab\U00020000\U00020001!? cd",
    "   leading and trailing   ", "a  \n\n  b", "end\n  ", "end  \n", "x \r\n \r\n y", "12345 6789", "'tis the 'S",
    "\u0301AB cd", "ABCdef GHI's", "\u02b0ABC", "a/b//c!\n//d", "\ud800a\udc00 \udc00\ud800", "\t\tif (x):\r\n\t\t\treturn",
]


def random_text(rng):
    parts = []
    for _ in range(rng.randint(1, 24)):
        if rng.random() < 0.3:
            parts.append(rng.choice(SNIPPETS))
        else:
            pool = rng.choices(POOLS, WEIGHTS)[0]
            parts.append("".join(rng.choice(pool) for _ in range(rng.choice([1, 1, 1, 2, 3, 5]))))
    return "".join(parts)


def units(text):
    data = text.encode("utf-16-le", "surrogatepass")
    return [int.from_bytes(data[i:i + 2], "little") for i in range(0, len(data), 2)]


def lengths(text):
    """The lengths of the pieces under each rule, in UTF-16 units."""
    # Two halves next to each other are one character; a half on its own counts as U+FFFD.
    joined = text.encode("utf-16-le", "surrogatepass").decode("utf-16-le", "replace")
    result = []
    for pattern in COMPILED:
        pieces = pattern.findall(joined)
        assert "".join(pieces) == joined
        result.append([len(p.encode("utf-16-le")) // 2 for p in pieces])
    return result


def escape(text):
    return "".join(chr(u) if 0x20 <= u < 0x7F and u != 0x5C else f"\\u{u:04X}" for u in units(text))


def main():
    rng = random.Random(1)
    texts = FIXED + [random_text(rng) for _ in range(500)]
    path = os.path.join(os.path.dirname(os.path.abspath(__file__)), "split_golden.txt")
    with open(path, "w", encoding="ascii", newline="\n") as file:
        for text in texts:
            fields = [escape(text)] + [",".join(map(str, rule)) for rule in lengths(text)]
            file.write("\t".join(fields) + "\n")


if __name__ == "__main__":
    main()
