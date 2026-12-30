"""Makes the files BpeModelTests compares against: small tokenizers trained by Hugging Face `tokenizers` on text made
here, and the numbers that it and tiktoken give for hard pieces.

    pip install tiktoken==0.14.0 tokenizers==0.22.2 regex
    python make.py [folder to write to] [--fuzz]

Then, with tokenizers==1.0.1, which writes version 2.0 of tokenizer.json:

    python make.py --newer

With --fuzz it writes larger tokenizers and many random pieces instead, for a run by hand.
"""
import base64
import json
import pathlib
import random
import sys

import regex
import tiktoken
from tokenizers import Regex, Tokenizer, decoders, models, pre_tokenizers

PATTERNS = {
    "gpt2": r"""'s|'t|'re|'ve|'m|'ll|'d| ?\p{L}+| ?\p{N}+| ?[^\s\p{L}\p{N}]+|\s+(?!\S)|\s+""",
    "cl100k": r"""'(?i:[sdmt]|ll|ve|re)|[^\r\n\p{L}\p{N}]?+\p{L}++|\p{N}{1,3}+| ?[^\s\p{L}\p{N}]++[\r\n]*+|\s++$|\s*[\r\n]|\s+(?!\S)|\s""",
    "o200k": "|".join([
        r"""[^\r\n\p{L}\p{N}]?[\p{Lu}\p{Lt}\p{Lm}\p{Lo}\p{M}]*[\p{Ll}\p{Lm}\p{Lo}\p{M}]+(?i:'s|'t|'re|'ve|'m|'ll|'d)?""",
        r"""[^\r\n\p{L}\p{N}]?[\p{Lu}\p{Lt}\p{Lm}\p{Lo}\p{M}]+[\p{Ll}\p{Lm}\p{Lo}\p{M}]*(?i:'s|'t|'re|'ve|'m|'ll|'d)?""",
        r"""\p{N}{1,3}""", r""" ?[^\s\p{L}\p{N}]+[\r\n/]*""", r"""\s*[\r\n]+""", r"""\s+(?!\S)""", r"""\s+"""]),
    "llama3": r"""(?i:'s|'t|'re|'ve|'m|'ll|'d)|[^\r\n\p{L}\p{N}]?\p{L}+|\p{N}{1,3}| ?[^\s\p{L}\p{N}]+[\r\n]*|\s*[\r\n]+|\s+(?!\S)|\s+""",
}
MARKERS = ["<|endoftext|>", "<|user|>"]

# Hugging Face's Oniguruma reads {1,3}+ as "up to three, any number of times", so its files need it without the +.
HF_PATTERNS = {**PATTERNS, "cl100k": PATTERNS["cl100k"].replace(r"\p{N}{1,3}+", r"\p{N}{1,3}")}

WORDS = ("the of and to in is was that for it with as his on be at by had not are but from or have an they which one "
         "you were all her she there would their we him been has when who will more no if out so said what up its "
         "about into than them can only other new some could time these two may then do first any my now such like "
         "running runner runs quickly slowly lowest newer wider tokenizer tokenization internationalization "
         "café naïve Zürich São straße ça été über Ελλάδα λόγος привет мир строка 中文 分词 日本語 テキスト 한국어 "
         "مرحبا שלום हिन्दी में ไทย 😀 👍🏽 👨\u200d👩\u200d👧 𠀀𠀁 𝔘𝔫𝔦 e\u0301 \u00a0 ___ ... !!! ?! -- == != "
         "don't it's we'll I'M THEY'RE 0 1 2 12 123 1234567 3.14 2026 http://x.io/a/b?c=d").split(" ")


def made_up(count):
    """Many words of a few letters each, which give thousands of merges."""
    r = random.Random(0)
    letters = "etaoinshrdlucmfwypvbgkqjxzéàöñабвгдежзикαβγδε中文字語テキ한글"
    return ["".join(r.choices(letters, [1 / (i + 2) for i in range(len(letters))], k=r.randint(2, 12)))
            for _ in range(count)]


def corpus(seed, lines, extra=()):
    r = random.Random(seed)
    pool = WORDS + list(extra)
    weights = [1 / (i + 3) for i in range(len(pool))]
    for _ in range(lines):
        words = r.choices(pool, weights, k=r.randint(3, 14))
        yield r.choice([" ", " ", " ", "  ", "\n", "\t"]).join(words) + r.choice(["", ".", "\n", "\r\n", "   "])


def hard_texts(r):
    yield from [
        "", "a", " ", "  ", "\n", "\r\n\r\n", "\t\t  \n  ", "   leading and trailing   ",
        "Hello, world! It's 1234567.89 -- isn't it?", "I'M SURE THEY'LL'VE gone",
        "Tokenization of internationalization: tokenizers tokenize.",
        "café naïve Zürich São Paulo straße e\u0301te\u0301 \u00a0\u2009\u3000x",
        "Ελλάδα λόγος привет, мир! 中文分词测试。日本語のテキスト 한국어 텍스트", "مرحبا بالعالم שלום हिन्दी में ภาษาไทย",
        "😀😀😀 👍🏽 👨\u200d👩\u200d👧 🇳🇿 ab𠀀𠀁!? cd 𝔘𝔫𝔦𝔠𝔬𝔡𝔢", "\x00\x01\x7f\u0085\u2028\ufeff\ufffd\U0010ffff",
        "<|endoftext|> typed by a user <|user|>", "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
        "lowest newer wider running quickly " * 3, "http://x.io/a/b?c=d&e=f#g  ___.....!!!!!?!?!",
    ]
    for _ in range(12):
        yield "".join(r.choice(WORDS + [" ", " ", " ", "'", "\n", "z", "Q", "ß"]) for _ in range(r.randint(2, 25)))


def long_pieces(r, count=4, longest=600):
    """Pieces of 99 bytes and more, which are merged another way."""
    for unit in ["a", "ab", "the", " ", "\n", "é", "中", "😀", "ing ", "tokenization"]:
        size = len(unit.encode())
        yield unit * (99 // size)
        yield unit * (100 // size + 1)
    yield "a" * 1000
    for _ in range(count):
        yield "".join(r.choice(WORDS + list("abcdefgh")) for _ in range(r.randint(20, longest // 5)))


def train(rule, size, seed, lines, extra=()):
    from tokenizers import trainers

    hf = Tokenizer(models.BPE())
    step = pre_tokenizers.ByteLevel(add_prefix_space=False)
    if rule != "gpt2":
        step = pre_tokenizers.Sequence([
            pre_tokenizers.Split(Regex(HF_PATTERNS[rule]), behavior="removed", invert=True),
            pre_tokenizers.ByteLevel(add_prefix_space=False, use_regex=False)])
    hf.pre_tokenizer = step
    hf.decoder = decoders.ByteLevel()
    hf.train_from_iterator(corpus(seed, lines, extra), trainers.BpeTrainer(
        vocab_size=size, special_tokens=MARKERS, initial_alphabet=pre_tokenizers.ByteLevel.alphabet(),
        show_progress=False))
    return hf


def byte_letters():
    seen = list(range(33, 127)) + list(range(161, 173)) + list(range(174, 256))
    others = [b for b in range(256) if b not in seen]
    return {**{chr(b): b for b in seen}, **{chr(256 + i): b for i, b in enumerate(others)}}


def make(folder, rule, size, seed, lines, texts_of, fuzz_bytes, extra=()):
    hf = train(rule, size, seed, lines, extra)
    saved = json.loads(hf.to_str())
    (folder / f"{rule}.tokenizer.json").write_text(
        json.dumps(saved, ensure_ascii=False, separators=(",", ":")), encoding="utf-8")

    vocab = saved["model"]["vocab"]
    merges = [m if isinstance(m, list) else m.split(" ") for m in saved["model"]["merges"]]
    if rule == "gpt2":
        listed = {**vocab, **{t["content"]: t["id"] for t in saved["added_tokens"]}}
        (folder / "vocab.json").write_text(json.dumps(listed, ensure_ascii=False, separators=(",", ":")), "utf-8")
        (folder / "merges.txt").write_text(
            "#version: 0.2\n" + "".join(f"{a} {b}\n" for a, b in merges), "utf-8", newline="\n")

    # The same tokenizer in tiktoken's form, keeping the numbers.
    letters = byte_letters()
    ranks = {bytes(letters[c] for c in piece): number for piece, number in vocab.items() if piece not in MARKERS}
    order = [vocab[a + b] for a, b in merges]
    assert order == sorted(order) and len(set(order)) == len(order), "the numbers are not in the order of the merges"
    (folder / f"{rule}.tiktoken").write_text("".join(
        f"{base64.b64encode(piece).decode()} {number}\n" for piece, number in sorted(ranks.items(), key=lambda e: e[1])),
        "ascii", newline="\n")
    tik = tiktoken.Encoding(rule + str(seed), pat_str=PATTERNS[rule], mergeable_ranks=ranks, special_tokens={})

    # Hugging Face without any cutting, so that one piece is merged as it stands.
    uncut = Tokenizer.from_str(hf.to_str())
    uncut.pre_tokenizer = pre_tokenizers.ByteLevel(add_prefix_space=False, use_regex=False)
    plain = Tokenizer(uncut.model)
    plain.pre_tokenizer = uncut.pre_tokenizer

    def numbers(piece):
        ids = tik._encode_single_piece(piece)
        if isinstance(piece, str):
            other = plain.encode(piece).ids
            assert other == ids, f"Hugging Face and tiktoken differ on {piece!r}: {other} {ids}"
        return ids

    cases = {}
    for text in texts_of:
        pieces = regex.findall(PATTERNS[rule], text)
        assert "".join(pieces) == text, f"{rule} does not cover {text!r}"
        for piece in pieces:
            cases[piece] = numbers(piece)
        # Cutting and then merging each piece is what both libraries do with a whole text.
        if not any(marker in text for marker in MARKERS):
            whole = [n for piece in pieces for n in cases[piece]]
            assert hf.encode(text).ids == whole, f"Hugging Face differs on the text {text!r}"
            assert tik.encode_ordinary(text) == whole, f"tiktoken differs on the text {text!r}"
    r = random.Random(seed + 1)
    for piece in long_pieces(r):
        cases[piece] = numbers(piece)

    # Pieces need not be text: any bytes can be merged. Only tiktoken can be asked about these.
    raw = [[base64.b64encode(piece).decode(), numbers(piece)] for piece in (
        bytes(r.choices(range(256), k=r.randint(1, n))) for n in [8] * fuzz_bytes[0] + [300] * fuzz_bytes[1])]
    return {"markers": {t["content"]: t["id"] for t in saved["added_tokens"]},
            "pieces": [[piece, ids] for piece, ids in cases.items()], "bytes": raw}


def newer(folder):
    """Writes the GPT-2 file again as tokenizers 1.0 does, after checking that it gives the same numbers."""
    gold = json.loads((folder / "cases.json").read_text("utf-8"))
    for rule in ["gpt2"]:
        hf = Tokenizer.from_file(str(folder / f"{rule}.tokenizer.json"))
        written = hf.to_str()
        assert json.loads(written)["version"] == "2.0", "this needs tokenizers 1.0"
        (folder / f"{rule}.v2.tokenizer.json").write_text(written, "utf-8")
        whole = Tokenizer.from_str(written).compile()
        for piece, ids in gold[rule]["pieces"]:
            if regex.findall(HF_PATTERNS[rule], piece) == [piece] and not any(m in piece for m in MARKERS):
                got = whole.encode_batch([piece])[0]
                assert list(getattr(got, "ids", got)) == ids, f"version 1.0 differs on {piece!r}"


def main():
    if "--newer" in sys.argv:
        return newer(pathlib.Path(__file__).parent)
    args = [a for a in sys.argv[1:] if a != "--fuzz"]
    fuzz = "--fuzz" in sys.argv
    folder = pathlib.Path(args[0] if args else pathlib.Path(__file__).parent)
    folder.mkdir(parents=True, exist_ok=True)
    gold = {}
    for seed, rule in enumerate(PATTERNS, start=1):
        r = random.Random(seed)
        if fuzz:
            extra = made_up(8000)
            texts = [t for _ in range(150) for t in hard_texts(r)] + list(corpus(seed + 100, 3000, extra))
            texts += list(long_pieces(r, 1500, 3000))
            gold[rule] = make(folder, rule, 8000, seed, 30000, texts, (20000, 1000), extra)
        else:
            gold[rule] = make(folder, rule, 700 if rule == "gpt2" else 500, seed, 1500, hard_texts(r), (40, 3))
        print(rule, len(gold[rule]["pieces"]), "pieces", len(gold[rule]["bytes"]), "of bytes")
    (folder / "cases.json").write_text(json.dumps(gold, ensure_ascii=False, separators=(",", ":")), "utf-8")


main()
