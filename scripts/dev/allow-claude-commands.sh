#!/bin/bash
# Adds swift build/test, docker and git commands (NOT repo scripts: the agent can edit those, so excluding them would defeat the sandbox) to this project's Claude Code
# sandbox.excludedCommands so they run outside the sandbox. Idempotent, keeps existing settings.
# Run it yourself in a normal terminal, then restart the Claude Code session.
set -euo pipefail
cd "$(dirname "$0")/../.."
python3 - "$@" <<'PY'
import json, os, sys
os.makedirs(".claude", exist_ok=True)
p = ".claude/settings.json"
s = json.load(open(p)) if os.path.exists(p) else {}
ex = s.setdefault("sandbox", {}).setdefault("excludedCommands", [])
default = ["swift build", "swift test", "docker", "git init", "git add", "git commit", "git push"]
# Pass entries as arguments to add only those, e.g.: allow-claude-commands.sh "swift build" "swift test"
for c in (sys.argv[1:] or default):
    if c not in ex:
        ex.append(c)
json.dump(s, open(p, "w"), indent=2)
print(json.dumps(s["sandbox"], indent=2))
PY
