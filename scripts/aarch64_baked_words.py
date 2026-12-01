"""AArch64 baking fields shared with the native decoder and handlers."""

import re
from pathlib import Path


SOURCE = Path(__file__).resolve().parents[1] / "libfibercpu/src/aarch64"


def read_baking_fields():
    fields = {"PARTIAL": {}, "PC_RELATIVE": {}, "TRANSFER": set()}
    for line in (SOURCE / "baking_fields.def").read_text().splitlines():
        if not line or line.startswith(("//", "#")):
            continue
        rule, args = re.fullmatch(r"A64_BAKED_(\w+)\(([^)]+)\)", line).groups()
        values = args.split(", ")
        if rule == "PARTIAL":
            encoding, kind, selector, value, immediate = values
            fields[rule].setdefault(encoding, []).append(
                (kind, int(selector, 16), int(value, 16), int(immediate, 16)))
        elif rule == "PC_RELATIVE":
            kind, immediate = values
            fields[rule][kind] = int(immediate, 16)
        else:
            kind, = values
            fields[rule].add(kind)
    return fields


def read_encoding_buckets():
    source = (SOURCE / "decoder.h").read_text()
    rules = source.split("constexpr EncodingRule EncodingRules[] = {", 1)[1].split("};", 1)[0]
    buckets = [[] for _ in range(256)]
    for line in rules.strip().splitlines():
        mask, value, encoding = re.fullmatch(
            r"\s*\{(0x[0-9a-f]+), (0x[0-9a-f]+), Encoding::(\w+)\},(?:\s*//.*)?", line
        ).groups()
        mask, value = int(mask, 16), int(value, 16)
        for prefix, bucket in enumerate(buckets):
            if prefix & (mask >> 24) == value >> 24:
                bucket.append((mask, value, encoding))
    return buckets


BAKING_FIELDS = read_baking_fields()
ENCODING_BUCKETS = read_encoding_buckets()


def encoding_for(word):
    for mask, value, encoding in ENCODING_BUCKETS[word >> 24]:
        if word & mask == value:
            return encoding
    return "Unallocated"


def canonicalize_baked_word(word):
    return word & ~BAKING_FIELDS["PC_RELATIVE"].get(encoding_for(word), 0)


def is_baked_transfer(word):
    # Plans contain decoded, bakeable instructions. Their transfer kinds
    # have the same names as the decoder's encoding families.
    return encoding_for(word) in BAKING_FIELDS["TRANSFER"]
