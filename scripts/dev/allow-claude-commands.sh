#!/bin/bash
# Adds the build, test, docker and git commands to this project's Claude Code
# sandbox.excludedCommands so they run outside the sandbox. Idempotent, keeps existing settings.
# Run it yourself in a normal terminal, then restart the Claude Code session.
set -euo pipefail
cd "$(dirname "$0")/../.."
python3 - <<'PY'
import json, os
os.makedirs(".claude", exist_ok=True)
p = ".claude/settings.json"
s = json.load(open(p)) if os.path.exists(p) else {}
ex = s.setdefault("sandbox", {}).setdefault("excludedCommands", [])
for c in ["swift build", "swift test", "docker",
          "git init", "git add", "git commit", "git push",
          "scripts/build.sh", "scripts/test.sh", "scripts/test/sftp-server.sh"]:
    if c not in ex:
        ex.append(c)
json.dump(s, open(p, "w"), indent=2)
print(json.dumps(s["sandbox"], indent=2))
PY
