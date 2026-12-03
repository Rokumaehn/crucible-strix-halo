import json, sys
from tokenizers import Tokenizer

tok = Tokenizer.from_file(r"C:\qwen\tokenizer.json")
samples = json.load(open(sys.argv[1], encoding="utf-8"))
out = []
for s in samples:
    ids = tok.encode(s, add_special_tokens=False).ids
    ids_sp = tok.encode(s, add_special_tokens=True).ids
    rt = tok.decode(ids, skip_special_tokens=False)
    out.append({"s": s, "ids": ids, "ids_special": ids_sp, "roundtrip": rt})
with open(sys.argv[2], "w", encoding="utf-8") as f:
    json.dump(out, f, ensure_ascii=False)
