#!/usr/bin/env bash
# Records speech over the OpenAI Realtime API against the live service, or measures how faithfully the model reads varied inputs.
#
#   tools/record-realtime.sh --env-file <file> record   --out <fixture dir>
#   tools/record-realtime.sh --env-file <file> fidelity --report <file>
#
# The env file is only read for OPENAI_API_KEY; the value goes to the tool's environment and nowhere else (never to an argument, a log or a
# trace). Fixtures are scrubbed before they are written. Needs the .NET 10 SDK on PATH. Runs real calls, which cost a fraction of a cent each.
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
ENV_FILE=""
if [ "${1:-}" = "--env-file" ]; then ENV_FILE="${2:-}"; shift 2; fi
[ -n "$ENV_FILE" ] || { echo "--env-file is required" >&2; exit 2; }
value="$(grep '^OPENAI_API_KEY=' "$ENV_FILE" | tail -n1 | cut -d= -f2- | tr -d "\"'" || true)"
[ -n "$value" ] || { echo "no OPENAI_API_KEY in the env file" >&2; exit 2; }
export OPENAI_API_KEY="$value"
unset value
exec dotnet run --project "$ROOT/tools/OneLlm.RecordRealtime" -c Release -- "$@"
