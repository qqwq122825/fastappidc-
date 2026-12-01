"""Offline UI control-flow contract; no supplier requests or secret values are read."""
from pathlib import Path
import json
import sys

native = Path(sys.argv[1]).read_text(encoding='utf-8-sig')
web = Path(sys.argv[2]).read_text(encoding='utf-8-sig')
result = {
    'native_http_confirmation': 'HTTP 明文提示' in native,
    'web_http_confirmation': "window.confirm('此 HTTP API" in web,
}
print(json.dumps(result, sort_keys=True))
sys.exit(2 if any(result.values()) else 0)
