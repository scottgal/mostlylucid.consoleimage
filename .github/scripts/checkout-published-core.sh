#!/usr/bin/env bash
# Start from the default branch. Only build a Core tag already in its history.
set -euo pipefail

[[ "$UPSTREAM_REPO" == "$GITHUB_REPOSITORY" ]] || exit 1
[[ "$UPSTREAM_SHA" =~ ^[0-9a-f]{40}$ ]] || exit 1
git merge-base --is-ancestor "$UPSTREAM_SHA" HEAD
case "$UPSTREAM_EVENT" in
  push) tag="$UPSTREAM_REF" ;;
  workflow_dispatch)
    tag=$(git tag --points-at "$UPSTREAM_SHA" -l 'consoleimage-v[0-9]*' --sort=-v:refname | head -1)
    ;;
  *) exit 1 ;;
esac
[[ "$tag" =~ ^consoleimage-v[0-9]+\.[0-9]+\.[0-9]+(-[0-9A-Za-z.-]+)?$ ]] || exit 1
[[ "$(git rev-parse --verify "refs/tags/$tag^{commit}")" == "$UPSTREAM_SHA" ]] || exit 1
git checkout --detach "$UPSTREAM_SHA"
echo "PUBLISHED_CORE_VERSION=${tag#consoleimage-v}" >> "$GITHUB_ENV"
