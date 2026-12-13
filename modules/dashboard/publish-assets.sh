#!/bin/sh
set -eu

source=/opt/dashboard
volume=/srv/dashboard
html=$volume/html
builds=$volume/builds
stage=$volume/.publish
mkdir -p "$html" "$builds"
exec 9>"$volume/.publish.lock"
flock -x 9
rm -rf "$stage"
mkdir "$stage"
trap 'rm -rf "$stage"' EXIT

(cd "$source" && find . -type f) > "$stage/files"
sort -o "$stage/files" "$stage/files"
while IFS= read -r file; do
    sha256sum "$source/$file"
done < "$stage/files" > "$stage/checksums"

# The live index symlink doubles as the commit record. A publisher interrupted
# before switching it cannot lose either of the live build manifests.
active=$(readlink "$html/index.html" || :)
active=${active%/index.html}
active=${active##*/}
previous=
if [ -n "$active" ]; then
    previous=$(cat "$builds/$active/previous")
fi

while IFS= read -r file; do
    case "$file" in
        ./index.html) continue ;;
        ./assets/*)
            if [ -f "$html/$file" ]; then
                cmp "$source/$file" "$html/$file" || exit 1
                continue
            fi ;;
    esac
    mkdir -p "$(dirname "$html/$file")"
    cp "$source/$file" "$stage/file"
    mv -f "$stage/file" "$html/$file"
done < "$stage/files"

if [ -z "$active" ] || ! cmp -s "$stage/checksums" "$builds/$active/checksums"; then
    for next in 1 2 3; do
        if [ "$next" != "$active" ] && [ "$next" != "$previous" ]; then break; fi
    done
    mkdir "$stage/build"
    cp "$source/index.html" "$stage/build/index.html"
    cp "$stage/files" "$stage/checksums" "$stage/build/"
    printf '%s\n' "$active" > "$stage/build/previous"
    rm -rf "$builds/$next"
    mv "$stage/build" "$builds/$next"
    ln -s "../builds/$next/index.html" "$stage/index.html"
    mv -f "$stage/index.html" "$html/index.html"
    previous=$active
    active=$next
fi

cp "$builds/$active/files" "$stage/keep"
if [ -n "$previous" ]; then
    cat "$builds/$previous/files" >> "$stage/keep"
fi
(cd "$html" && find . -type f) > "$stage/published"
while IFS= read -r file; do
    if ! grep -Fxq -- "$file" "$stage/keep"; then
        rm -f "$html/$file"
    fi
done < "$stage/published"
find "$html" -mindepth 1 -depth -type d -empty -exec rmdir {} \;
for build in 1 2 3; do
    if [ "$build" != "$active" ] && [ "$build" != "$previous" ]; then
        rm -rf "$builds/$build"
    fi
done
