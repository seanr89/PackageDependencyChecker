#!/usr/bin/env bash
set -euo pipefail

# Calculate the next semantic version from a current tag and commit message.
# Usage: scripts/next-version.sh <current-version> <commit-message>
#
# Bump directives (case-insensitive, checked anywhere in the commit message):
#   #major -> (major + 1).0.0
#   #minor -> major.(minor + 1).0
#   #patch -> major.minor.(patch + 1)
# Default (no directive found): minor

if [[ $# -lt 2 ]]; then
  echo "Usage: $0 <current-version> <commit-message>" >&2
  exit 1
fi

raw_version="${1#v}"
message="$2"

if [[ ! "$raw_version" =~ ^([0-9]+)\.([0-9]+)\.([0-9]+)$ ]]; then
  echo "Error: Invalid semantic version '$1' (expected vX.Y.Z or X.Y.Z)." >&2
  exit 1
fi

major="${BASH_REMATCH[1]}"
minor="${BASH_REMATCH[2]}"
patch="${BASH_REMATCH[3]}"

# Normalize to lowercase for case-insensitive matching.
lower_msg="$(printf '%s' "$message" | tr '[:upper:]' '[:lower:]')"

# Match hashtags bounded by non-alphanumeric/underscore chars (or start/end).
if [[ "$lower_msg" =~ (^|[^[:alnum:]_])#major([^[:alnum:]_]|$) ]]; then
  bump="major"
elif [[ "$lower_msg" =~ (^|[^[:alnum:]_])#minor([^[:alnum:]_]|$) ]]; then
  bump="minor"
elif [[ "$lower_msg" =~ (^|[^[:alnum:]_])#patch([^[:alnum:]_]|$) ]]; then
  bump="patch"
else
  bump="minor"
fi

case "$bump" in
  major)
    major=$((major + 1))
    minor=0
    patch=0
    ;;
  minor)
    minor=$((minor + 1))
    patch=0
    ;;
  patch)
    patch=$((patch + 1))
    ;;
esac

echo "v${major}.${minor}.${patch}"
