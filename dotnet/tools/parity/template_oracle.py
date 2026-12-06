"""Render chat prompts through the real server template to produce the tool-prompt parity golden file.

Unlike jinja_oracle.py (which feeds the Jinja context directly), this goes through server.api.validate_request
and server.template.ChatTemplate, so it covers what ModelTokenizer.RenderChat must reproduce: the tools block,
the tools the choice forbids, and the system instruction a required or named choice adds. Each scenario is a chat
request body; the result is recorded as {"name", "out"} or {"name", "error"}.

Usage: template_oracle.py <scenarios.json> <golden.json>
"""
import json
import sys
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[3]))

from server.api import validate_request          # noqa: E402
from server.template import ChatTemplate         # noqa: E402

CHECKPOINT = Path(r"C:\qwen")
template = ChatTemplate(str(CHECKPOINT))


def render(body):
    """Mirrors tokenization.ModelTokenizer.render_prompt for a checkpoint with no RA-8 content escaping.

    structured is False because the ported engine has no constraint support (http.py structured_options reads
    backend.constraint_ready), so validate_request leaves render_tools as None and the template renders each
    function's strict flag as the client sent it. /v1/chat/completions has no adapter, so render_strict keeps
    its True default.
    """
    request = validate_request(body, "chat", "crucible", structured=False)
    rendered = request.tools if request.render_tools is None else request.render_tools
    options = {} if request.preserve_thinking is None else dict(preserve_thinking=request.preserve_thinking)
    return template.render(request.messages, request.enable_thinking, request.reasoning_effort, rendered,
                           request.tool_choice, add_generation_prompt=True, **options)


scenarios = json.load(open(sys.argv[1], encoding="utf-8"))
results = []
for scenario in scenarios:
    try:
        results.append({"name": scenario["name"], "out": render(scenario["body"])})
    except Exception as exc:  # noqa: BLE001 - surface any gap loudly in the golden
        results.append({"name": scenario["name"], "error": type(exc).__name__ + ": " + str(exc)})

with open(sys.argv[2], "w", encoding="utf-8") as handle:
    json.dump(results, handle, ensure_ascii=False, indent=2)
print(f"rendered {len(results)} scenarios -> {sys.argv[2]}")