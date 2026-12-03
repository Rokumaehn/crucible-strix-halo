"""Render the real Qwen chat template with jinja2 to produce the byte-parity golden file.

Mirrors server/template.py exactly: ImmutableSandboxedEnvironment(trim_blocks=True,
lstrip_blocks=True), the raise_exception global, and the HF-style tojson filter
(ensure_ascii=False, no HTML escaping). Each scenario in the input JSON is rendered with its
context; the result is recorded as {"name", "out"} on success or {"name", "error"} when
raise_exception fires. Usage: jinja_oracle.py <scenarios.json> <golden.json>
"""
import json
import sys
from pathlib import Path

from jinja2.sandbox import ImmutableSandboxedEnvironment

TEMPLATE_PATH = Path(r"C:\qwen\chat_template.jinja")


class TemplateRaisedException(Exception):
    pass


def raise_template_error(message):
    raise TemplateRaisedException(str(message))


environment = ImmutableSandboxedEnvironment(trim_blocks=True, lstrip_blocks=True)
environment.globals["raise_exception"] = raise_template_error
environment.filters["tojson"] = lambda value, ensure_ascii=False, **kwargs: json.dumps(
    value, ensure_ascii=ensure_ascii, **kwargs)
template = environment.from_string(TEMPLATE_PATH.read_text(encoding="utf-8"))

scenarios = json.load(open(sys.argv[1], encoding="utf-8"))
results = []
for scenario in scenarios:
    try:
        rendered = template.render(**scenario["context"])
        results.append({"name": scenario["name"], "out": rendered})
    except TemplateRaisedException as exc:
        results.append({"name": scenario["name"], "error": str(exc)})
    except Exception as exc:  # noqa: BLE001 - surface any engine gap loudly in the golden
        results.append({"name": scenario["name"],
                        "error": "UNEXPECTED " + type(exc).__name__ + ": " + str(exc)})

with open(sys.argv[2], "w", encoding="utf-8") as handle:
    json.dump(results, handle, ensure_ascii=False, indent=2)
print(f"rendered {len(results)} scenarios -> {sys.argv[2]}")
