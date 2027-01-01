"""Writes the Parquet fixtures with pyarrow (made with 27.0.0) and, from what pyarrow reads back, the values expected.

    python3 -I make_fixtures.py OUTPUT_DIRECTORY

Run with a virtual environment that has the released pyarrow package. Every file of one table must read to the same
values, which this checks, so each table's values are stored once.
"""
import datetime as dt
import decimal
import json
import math
import os
import random
import sys
import uuid

import pyarrow as pa
import pyarrow.parquet as pq

out = sys.argv[1]
N = 240
rnd = random.Random(7)


def column(make, type, missing=0.15):
    return pa.array([None if rnd.random() < missing else make(i) for i in range(N)], type)


def whole(bits, signed):
    low, high = (-(1 << bits - 1), (1 << bits - 1) - 1) if signed else (0, (1 << bits) - 1)
    return lambda i: rnd.choice([low, high, 0, 1, rnd.randint(low, high)])


words = ["", "a", "Boston", "twelve bytes", "thirteen byte", "caf\u00e9 \U0001F600", "x" * 40, "prefix-1", "prefix-2"]


def number(i):
    return rnd.choice([0.0, -0.0, 1.5, float("nan"), float("inf"), float("-inf"), rnd.uniform(-1e6, 1e6)])


def dec(precision, scale):
    return lambda i: decimal.Decimal(rnd.randint(-(10 ** precision - 1), 10 ** precision - 1)).scaleb(-scale, decimal.Context(prec=50))


def maybe(value):
    return None if rnd.random() < 0.15 else value


def items(make, most=4):
    return lambda i: [maybe(make(i)) for _ in range(rnd.randint(0, most))]


word = lambda i: rnd.choice(words)
small = whole(32, True)

flat = {
    "id": pa.array(range(N), pa.int64()),
    "bool": column(lambda i: rnd.random() < 0.5, pa.bool_()),
    "int8": column(whole(8, True), pa.int8()),
    "int16": column(whole(16, True), pa.int16()),
    "int32": column(whole(32, True), pa.int32()),
    "int64": column(whole(64, True), pa.int64()),
    "uint8": column(whole(8, False), pa.uint8()),
    "uint16": column(whole(16, False), pa.uint16()),
    "uint32": column(whole(32, False), pa.uint32()),
    "uint64": column(whole(64, False), pa.uint64()),
    "float16": column(lambda i: rnd.choice([0.0, 1.5, -2.25, float("nan"), float("inf")]), pa.float16()),
    "float": column(number, pa.float32()),
    "double": column(number, pa.float64()),
    "required": pa.array([rnd.randint(0, 9) for _ in range(N)], pa.int32()),
    "empty": pa.array([None] * N, pa.int32()),
    "nothing": pa.array([None] * N, pa.null()),
    "date": column(lambda i: rnd.randint(-100000, 100000), pa.date32()),
    "time_ms": column(lambda i: rnd.randint(0, 86_399_999), pa.time32("ms")),
    "time_us": column(lambda i: rnd.randint(0, 86_399_999_999), pa.time64("us")),
    "time_ns": column(lambda i: rnd.randint(0, 86_399_999_999_999), pa.time64("ns")),
    "ts_ms": column(lambda i: rnd.randint(-2**40, 2**40), pa.timestamp("ms")),
    "ts_us_utc": column(lambda i: rnd.randint(-2**50, 2**50), pa.timestamp("us", tz="UTC")),
    "ts_ns": column(lambda i: rnd.randint(-2**60, 2**60), pa.timestamp("ns")),
    "dec9": column(dec(9, 2), pa.decimal128(9, 2)),
    "dec18": column(dec(18, 6), pa.decimal128(18, 6)),
    "dec38": column(dec(38, 10), pa.decimal128(38, 10)),
    "string": column(word, pa.string()),
    "unique": column(lambda i: "row %05d %s" % (i, rnd.choice(words)), pa.string()),
    "binary": column(lambda i: bytes(rnd.randrange(256) for _ in range(rnd.randint(0, 20))), pa.binary()),
    "fixed": column(lambda i: bytes(rnd.randrange(256) for _ in range(5)), pa.binary(5)),
    "uuid": column(lambda i: uuid.UUID(int=rnd.getrandbits(128)).bytes, pa.uuid()),
}

nested = {
    "id": pa.array(range(N), pa.int64()),
    "list_int": column(items(small), pa.list_(pa.int32())),
    "list_string": column(items(word), pa.list_(pa.string())),
    "list_required": pa.array([[1] * rnd.randint(0, 3) for _ in range(N)],
                              pa.list_(pa.field("element", pa.int32(), nullable=False))),
    "list_list": column(items(items(small, 3), 3), pa.list_(pa.list_(pa.int32()))),
    "struct": column(lambda i: {"a": maybe(small(i)), "b": maybe(word(i))}, pa.struct([("a", pa.int32()), ("b", pa.string())])),
    "list_struct": column(items(lambda i: {"a": maybe(small(i)), "b": maybe([maybe(word(i))] * rnd.randint(0, 2))}),
                          pa.list_(pa.struct([("a", pa.int32()), ("b", pa.list_(pa.string()))]))),
    "struct_struct": column(lambda i: {"s": maybe({"x": maybe(number(i)), "y": maybe([small(i)])}), "z": small(i)},
                            pa.struct([("s", pa.struct([("x", pa.float64()), ("y", pa.list_(pa.int32()))])), ("z", pa.int32())])),
    "map": column(lambda i: [("k%d" % k, maybe(small(i))) for k in range(rnd.randint(0, 3))], pa.map_(pa.string(), pa.int32())),
    "vector": column(lambda i: [maybe(rnd.uniform(-1, 1)) for _ in range(4)], pa.list_(pa.float32(), 4)),
}
flat, nested = pa.table(flat), pa.table(nested)


def value(x, t):
    """One value as JSON: numbers that are stored as numbers, bytes as hex, NaN and infinities as text."""
    if x is None:
        return None
    if isinstance(t, pa.BaseExtensionType):
        return value(x, t.storage_type)
    if pa.types.is_struct(t):
        return {f.name: value(x[f.name], f.type) for f in t}
    if pa.types.is_map(t):
        return [{"key": value(k, t.key_type), "value": value(v, t.item_type)} for k, v in x]
    if pa.types.is_list(t) or pa.types.is_fixed_size_list(t):
        return [value(v, t.value_type) for v in x]
    if isinstance(x, float):
        return "NaN" if math.isnan(x) else ("Infinity" if x > 0 else "-Infinity") if math.isinf(x) else x
    if pa.types.is_decimal(t):
        return str(int(x.scaleb(t.scale, decimal.Context(prec=50))))
    if isinstance(x, uuid.UUID):
        return x.bytes.hex()
    if isinstance(x, bytes):
        return x.hex()
    if pa.types.is_uint64(t):
        return str(x)
    return x


def values(table):
    result = {}
    for name, field in zip(table.column_names, table.schema):
        c = table.column(name)
        t = field.type
        # Dates and times as the numbers that are stored, which datetime could not all hold.
        if pa.types.is_date32(t) or pa.types.is_time32(t):
            c = c.cast(pa.int32())
        elif pa.types.is_time64(t) or pa.types.is_timestamp(t):
            c = c.cast(pa.int64())
        result[name] = [value(x, c.type) for x in c.to_pylist()]
    return result


def dump(name, data):
    with open(os.path.join(out, name), "w") as f:
        json.dump(data, f, separators=(",", ":"), ensure_ascii=True)
        f.write("\n")


def write(name, table, expected, **options):
    path = os.path.join(out, name)
    pq.write_table(table, path, **options)
    back = pq.read_table(path)
    if expected is not None:
        want = {k: expected[k] for k in back.column_names}
        got = values(back)
        for k in want:
            assert json.dumps(got[k]) == json.dumps(want[k]), (name, k)
    meta = pq.ParquetFile(path).metadata
    used = sorted({e for g in range(meta.num_row_groups) for c in range(meta.num_columns)
                   for e in meta.row_group(g).column(c).encodings})
    print(name, os.path.getsize(path), "bytes", meta.num_row_groups, "row groups", used)
    return back


common = dict(row_group_size=100, data_page_size=256, write_batch_size=16)
expected_flat = values(write("flat_v1_snappy.parquet", flat, None, compression="snappy", **common))
expected_nested = values(write("nested_v1_snappy.parquet", nested, None, compression="snappy", **common))
dump("flat.json", expected_flat)
dump("nested.json", expected_nested)

for t, table, expected in [("flat", flat, expected_flat), ("nested", nested, expected_nested)]:
    write(t + "_v2_zstd.parquet", table, expected, compression="zstd", data_page_version="2.0", **common)
    write(t + "_plain_gzip.parquet", table, expected, compression="gzip", use_dictionary=False, **common)
    write(t + "_v2_lz4.parquet", table, expected, compression="lz4", data_page_version="2.0", use_dictionary=False, **common)

delta = ["id", "int8", "int16", "int32", "int64", "uint32", "uint64", "date", "time_us", "ts_ns", "required", "empty"]
split = ["float16", "float", "double", "dec38", "fixed"]
encodings = {c: "DELTA_BINARY_PACKED" for c in delta}
encodings.update({c: "BYTE_STREAM_SPLIT" for c in split})
encodings.update({"string": "DELTA_BYTE_ARRAY", "unique": "DELTA_BYTE_ARRAY", "binary": "DELTA_LENGTH_BYTE_ARRAY", "bool": "RLE"})
chosen = flat.select(delta + split + ["string", "unique", "binary", "bool"])
for version in ("1.0", "2.0"):
    write("encodings_v%s.parquet" % version[0], chosen, expected_flat, compression="none", use_dictionary=False,
          column_encoding=encodings, data_page_version=version, **common)
write("fixed_delta.parquet", flat.select(["fixed"]), expected_flat, compression="none", use_dictionary=False,
      column_encoding={"fixed": "DELTA_BYTE_ARRAY"}, **common)

# A dictionary that is full part of the way, after which the pages are plain.
write("fallback.parquet", flat.select(["id", "unique", "int64", "string"]), expected_flat, compression="none",
      dictionary_pagesize_limit=200, row_group_size=240, data_page_size=128, write_batch_size=8)
write("decimal_integers.parquet", flat.select(["dec9", "dec18", "dec38"]), expected_flat, store_decimal_as_integer=True)

at = pa.array([None if i % 7 == 0 else rnd.randint(-2**60, 2**60) for i in range(N)], pa.timestamp("ns"))
write("int96.parquet", pa.table({"at": at}), None, use_deprecated_int96_timestamps=True, **common)
dump("int96.json", values(pq.read_table(os.path.join(out, "int96.parquet"))))

# Several files of one data: a narrower type in one, and a column that the other lacks.
write("part-0.parquet", pa.table({"id": pa.array(range(0, 50), pa.int32()), "x": pa.array([i / 4 for i in range(50)], pa.float32()),
                                  "tag": pa.array(["a", "b"] * 25)}), None, row_group_size=20)
write("part-1.parquet", pa.table({"id": pa.array(range(50, 120), pa.int64()), "x": pa.array([i / 3 for i in range(70)], pa.float64()),
                                  "extra": pa.array([None if i % 5 == 0 else i for i in range(70)], pa.uint8())}), None,
      row_group_size=30)

# Sorted values with statistics, for skipping: x rises within and across the row groups; y has NaN in one group.
y = [float(i) for i in range(400)]
for i in range(100, 200):
    y[i] = 150.0
y[150] = float("nan")
write("sorted.parquet", pa.table({
    "x": pa.array(range(400), pa.int32()),
    "y": pa.array(y, pa.float64()),
    "s": pa.array(["%04d" % i for i in range(400)]),
    "maybe": pa.array([None if i < 100 else i for i in range(400)], pa.int64()),
    "when": pa.array([dt.datetime(2020, 1, 1) + dt.timedelta(hours=i) for i in range(400)], pa.timestamp("ns"))}),
    None, row_group_size=100)

# A codec that is not read, for the error.
write("brotli.parquet", flat.select(["id"]), expected_flat, compression="brotli")
# With a CRC-32 on every page, for checking them, in both kinds of data page.
checked = flat.select(["id", "int64", "double", "string", "unique", "bool"])
write("crc_v1.parquet", checked, expected_flat, compression="snappy", write_page_checksum=True, **common)
write("crc_v2.parquet", checked, expected_flat, compression="zstd", data_page_version="2.0", write_page_checksum=True, **common)
write("crc_nested.parquet", nested, expected_nested, compression="none", write_page_checksum=True, **common)
write("clash.parquet", pa.table({"id": pa.array(["one"]), "x": pa.array([1.0]), "tag": pa.array(["a"])}), None)
