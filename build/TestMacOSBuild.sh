#!/bin/bash
set -e

repo=$(cd -P -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd)
fixture=$(mktemp -d)
fixture=$(cd -P -- "$fixture" && pwd)
trap 'rm -rf -- "$fixture"' EXIT

test_failed() {
    printf 'macOS build test failed on line %s\n' "$1" >&2
    exit 1
}
trap 'test_failed "$LINENO"' ERR

checkout="$fixture/source checkout"
mkdir -p -- "$fixture/bin" "$checkout" "$fixture/untouched"
cp -- "$repo/build-macos.sh" "$checkout/"
for app in sip-testing-tool sip-console sip-mock-server; do
    mkdir -p -- "$checkout/src/$app"
    touch "$checkout/src/$app/$app.csproj"
done

cat > "$fixture/bin/uname" <<'UNAME'
#!/bin/bash
if [[ $1 == -s ]]; then printf 'Darwin\n'; else printf 'arm64\n'; fi
UNAME

export MACOS_TEST_LINK_TARGET="$fixture/untouched"
cat > "$fixture/bin/dotnet" <<'DOTNET'
#!/bin/bash
set -e
case "$1" in
    --version) printf '10.0.303\n'; exit 0 ;;
    --info) printf 'Host:\n  Architecture: arm64\n'; exit 0 ;;
    publish) app=$(basename -- "$2" .csproj) ;;
    *) exit 1 ;;
esac
while [[ $1 != --output ]]; do shift; done
publish_dir="$2"
mkdir -p -- "$publish_dir"
case ${MACOS_BUILD_MOCK:-} in
    publish-fails) exit 32 ;;
    invalid-executable) mkdir -- "$publish_dir/$app"; exit 0 ;;
    post-publish-link) ln -s -- "$MACOS_TEST_LINK_TARGET" "$PWD/artifacts/macos/osx-arm64/console" ;;
esac
printf '#!/bin/bash\n' > "$publish_dir/$app"
chmod +x -- "$publish_dir/$app"
DOTNET

MACOS_TEST_MV=$(command -v mv)
export MACOS_TEST_MV
cat > "$fixture/bin/mv" <<'MV'
#!/bin/bash
case "${MACOS_BUILD_MOCK:-}:$2" in
    replace-fails:*/.publish/console|restore-fails:*/.publish/console)
        printf 'Simulated replacement failure.\n' >&2
        exit 42
        ;;
    partial-replacement:*/.publish/console)
        mkdir -- "$3"
        exit 42
        ;;
    restore-fails:*/console.backup)
        printf 'Simulated restoration failure.\n' >&2
        exit 43
        ;;
esac
exec "$MACOS_TEST_MV" "$@"
MV
chmod +x -- "$fixture/bin/"*

build() {
    PATH="$fixture/bin:$PATH" "$BASH" "$checkout/build-macos.sh" "$1" > "$fixture/log" 2>&1
}

expect_failure() {
    local status=0
    MACOS_BUILD_MOCK=$1 build console || status=$?
    if [[ $status != "$2" ]] || ! grep -Fq -- "$3" "$fixture/log"; then
        cat "$fixture/log" >&2
        return 1
    fi
}

artifacts="$checkout/artifacts/macos"
rid="$artifacts/osx-arm64"
console="$rid/console"
backup="$console.backup"
staging="$artifacts/.publish"

build all || { cat "$fixture/log" >&2; exit 1; }
[[ -x $rid/desktop/sip-testing-tool && -x $console/sip-console && -x $rid/mock-server/sip-mock-server ]] || test_failed "$LINENO"
touch "$rid/desktop/keep" "$rid/mock-server/keep" "$console/obsolete" "$fixture/untouched/keep"

expect_failure publish-fails 32 'Publish failed'
expect_failure invalid-executable 1 'Publish did not produce an executable'
expect_failure replace-fails 42 'Simulated replacement failure'
[[ -x $console/sip-console && -f $console/obsolete && ! -e $backup && ! -e $staging ]] || test_failed "$LINENO"

expect_failure restore-fails 42 "It is saved at '$backup'. Once '$console' is clear, move the backup there."
[[ ! -e $console && -x $backup/sip-console && -f $backup/obsolete && ! -e $staging ]] || test_failed "$LINENO"
expect_failure normal 1 "Backup path '$backup' already exists"
[[ -f $backup/obsolete ]] || test_failed "$LINENO"
mv -- "$backup" "$console"

expect_failure partial-replacement 42 "It is saved at '$backup'."
[[ -d $console && -f $backup/obsolete && ! -e $staging ]] || test_failed "$LINENO"
rmdir -- "$console"
mv -- "$backup" "$console"

mkdir -- "$staging"
touch "$staging/keep"
expect_failure normal 1 'Wait for any running build'
[[ -f $staging/keep && -f $console/obsolete ]] || test_failed "$LINENO"
rm -- "$staging/keep"
rmdir -- "$staging"

ln -s -- "$fixture/untouched" "$backup"
[[ -L $backup ]] || test_failed "$LINENO"
expect_failure normal 1 "Backup path '$backup' already exists"
[[ -L $backup && -f $console/obsolete ]] || test_failed "$LINENO"
rm -- "$backup"

mv -- "$console" "$fixture/previous"
ln -s -- "$fixture/untouched" "$console"
[[ -L $console ]] || test_failed "$LINENO"
expect_failure normal 1 "Use a real directory for '$console'"
rm -- "$console"
expect_failure post-publish-link 1 "Use a real directory for '$console'"
[[ -L $console && -f $fixture/untouched/keep && ! -e $staging ]] || test_failed "$LINENO"
rm -- "$console"
mv -- "$fixture/previous" "$console"

build console || { cat "$fixture/log" >&2; exit 1; }
[[ -x $console/sip-console && ! -e $console/obsolete && ! -e $backup && ! -e $staging ]] || test_failed "$LINENO"
[[ -f $rid/desktop/keep && -f $rid/mock-server/keep ]] || test_failed "$LINENO"
printf 'macOS build regression tests passed.\n'
