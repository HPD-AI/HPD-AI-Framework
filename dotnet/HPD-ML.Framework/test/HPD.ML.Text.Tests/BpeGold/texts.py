# Whole texts and the numbers tiktoken gives for them with the tokenizers of this folder. Run after make.py.
#   pip install tiktoken && python texts.py
import base64, json, pathlib, random
import tiktoken

here = pathlib.Path(__file__).parent
patterns = {
    "gpt2": r"""'(?:[sdmt]|ll|ve|re)| ?\p{L}++| ?\p{N}++| ?[^\s\p{L}\p{N}]++|\s++$|\s+(?!\S)|\s""",
    "cl100k": r"""'(?i:[sdmt]|ll|ve|re)|[^\r\n\p{L}\p{N}]?+\p{L}++|\p{N}{1,3}+| ?[^\s\p{L}\p{N}]++[\r\n]*+|\s++$|\s*[\r\n]|\s+(?!\S)|\s""",
    "o200k": r"""[^\r\n\p{L}\p{N}]?[\p{Lu}\p{Lt}\p{Lm}\p{Lo}\p{M}]*[\p{Ll}\p{Lm}\p{Lo}\p{M}]+(?i:'s|'t|'re|'ve|'m|'ll|'d)?|[^\r\n\p{L}\p{N}]?[\p{Lu}\p{Lt}\p{Lm}\p{Lo}\p{M}]+[\p{Ll}\p{Lm}\p{Lo}\p{M}]*(?i:'s|'t|'re|'ve|'m|'ll|'d)?|\p{N}{1,3}| ?[^\s\p{L}\p{N}]+[\r\n/]*|\s*[\r\n]+|\s+(?!\S)|\s+""",
    "llama3": r"""(?i:'s|'t|'re|'ve|'m|'ll|'d)|[^\r\n\p{L}\p{N}]?\p{L}+|\p{N}{1,3}| ?[^\s\p{L}\p{N}]+[\r\n]*|\s*[\r\n]+|\s+(?!\S)|\s+""",
}
bits = ["the", " The", "ing", " a", "é", "ß", "中文", "\U00020000", "\U0001F600", "\U0001D400", "12345", "7", " ", "  ", "\n", "\r\n", "\t",
        "\u00a0", "\u3000", "'s", "'LL", "'\u017f", "!?", "...", "<|endoftext|>", "_", "-", "/", "\u0301", "Ω", "İ", "٣", "Ⅻ", "\x00"]
random.seed(7)
texts = ["", "Hello there", "ab\U00020000\U00020001!? cd", "a  \n\n  b   "] + ["".join(random.choice(bits) for _ in range(random.randint(1, 30))) for _ in range(300)]
gold = {}
for rule, pattern in patterns.items():
    ranks = {base64.b64decode(p): int(n) for p, n in (line.split() for line in (here / f"{rule}.tiktoken").read_text().splitlines() if line)}
    enc = tiktoken.Encoding(rule + "-texts", pat_str=pattern, mergeable_ranks=ranks, special_tokens={})
    gold[rule] = [enc.encode_ordinary(t) for t in texts]
(here / "texts.json").write_text(json.dumps({"texts": texts, "numbers": gold}, separators=(",", ":")))
