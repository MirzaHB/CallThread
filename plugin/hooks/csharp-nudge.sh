#!/bin/sh
# CallThread PreToolUse hook: when Claude is about to grep, glob or read C# source, add a short
# note (additionalContext) that the callthread tools answer structural questions exactly.
# It never denies, asks or changes the tool call, prints at most MAX_NUDGES notes per session,
# and exits 0 silently on anything unexpected. POSIX sh + grep + sed only (no jq).

[ "${CALLTHREAD_NUDGE:-1}" = "0" ] && { cat >/dev/null 2>&1; exit 0; }
MAX_NUDGES="${CALLTHREAD_NUDGE_MAX:-2}"

input=$(cat 2>/dev/null) || exit 0
[ -n "$input" ] || exit 0

field() { # first "name": "value" string field in the payload
  printf '%s' "$input" | tr '\n' ' ' \
    | sed -nE "s/.*\"$1\"[[:space:]]*:[[:space:]]*\"(([^\"\\\\]|\\\\.)*)\".*/\1/p" | head -n 1
}

tool=$(field tool_name)
cs_target='\.cs([^A-Za-z0-9_]|$)|(--type[= ]|-t )cs([^A-Za-z]|$)|"type"[[:space:]]*:[[:space:]]*"cs"|--include=[^ ]*\.cs'

kind=""
case "$tool" in
  Grep|Glob)
    tool_input=${input#*\"tool_input\"}
    if printf '%s' "$tool_input" | grep -Eq "$cs_target"; then
      kind=search
    elif [ "$tool" = Grep ]; then
      # No C# filter, but a C#-looking identifier searched in a C# repo ("OrderService", "IFoo.Bar").
      pattern=$(field pattern)
      cwd=$(field cwd)
      if printf '%s' "$pattern" | grep -Eq '^(class |interface |new )?[A-Z][A-Za-z0-9_]*(\.[A-Z][A-Za-z0-9_]*)*(\\?\()?$'; then
        for f in "$cwd"/*.sln "$cwd"/*.slnx "$cwd"/*.csproj "$cwd"/src/*.sln "$cwd"/src/*.slnx; do
          [ -e "$f" ] && { kind=search; break; }
        done
      fi
    fi
    ;;
  Bash)
    command_text=$(field command)
    word='(^|[^A-Za-z0-9_./-])'
    if printf '%s' "$command_text" | grep -Eq "$cs_target"; then
      if printf '%s' "$command_text" | grep -Eq "$word(grep|egrep|rg|ag|ack|findstr|find)([^A-Za-z0-9_-]|\$)"; then
        kind=search
      elif printf '%s' "$command_text" | grep -Eq "$word(cat|head|tail|less|more|bat)[[:space:]]"; then
        kind=read
      fi
    fi
    ;;
  Read)
    field file_path | grep -Eq '\.cs$' && kind=read
    ;;
esac
[ -n "$kind" ] || exit 0

session=$(field session_id | tr -cd 'A-Za-z0-9_-')
[ -n "$session" ] || session=unknown
state_dir="${CLAUDE_PLUGIN_DATA:-${TMPDIR:-/tmp}}/callthread-nudges"
mkdir -p "$state_dir" 2>/dev/null || exit 0
state="$state_dir/$session"
count=$(cat "$state" 2>/dev/null || echo 0)
case "$count" in ''|*[!0-9]*) count=0 ;; esac
[ "$count" -ge "$MAX_NUDGES" ] && exit 0
echo $((count + 1)) > "$state" 2>/dev/null || exit 0
# Forget sessions older than three days.
find "$state_dir" -type f -mtime +3 -exec rm -f {} + 2>/dev/null

if [ "$kind" = read ]; then
  note="CallThread tip: to see part of a C# file, get_source <Type.Member> returns just that member, file_outline <file> lists its members with line numbers, and describe_symbol summarizes a type without reading it. Read the whole file only when you need to edit it."
else
  note="CallThread tip: for C# symbols the callthread tools answer exactly, usually in one call: find_references or callers (who uses/calls X, including via interfaces), find_implementations, find_symbol (where X is defined), trace_flow 'POST /route' or a method (how a feature flows through DI and handlers), change_impact (what a change breaks). Keep grep for strings, config and comments."
fi

printf '{"hookSpecificOutput":{"hookEventName":"PreToolUse","additionalContext":"%s"}}\n' "$note"
exit 0
