#!/usr/bin/env bash
# Deletes old ci builds of the FatzMedia NuGet packages from GitHub Packages (NUGET.md, "Cleaning up old versions").
#
#   bash .github/scripts/prune-packages.sh
#
# Only x.y.z-ci.N versions are ever deleted, and never one that is among the newest KEEP of any package (the packages
# depend on each other at the same version, so a version is kept or deleted for all of them). Apps pin released versions
# (rc or stable), never a ci build, so no app has to be read. A failure while listing stops the run before the first
# deletion.
#
#   DRY_RUN   "false" deletes; anything else only lists (default)
#   KEEP      newest ci builds of each package that are kept (default 10)
#   MAX_DELETE  most versions deleted in one run; the rest go in later runs (default 400)
#   OWNER     the organisation that holds the packages (default FatzBomb)
#   GH_TOKEN  the token gh lists and deletes with
set -euo pipefail

DRY_RUN=${DRY_RUN:-true}
KEEP=${KEEP:-10}
MAX_DELETE=${MAX_DELETE:-400} # GitHub allows one token about 500 changes an hour
OWNER=${OWNER:-FatzBomb}
ci_pattern='^[0-9]+\.[0-9]+\.[0-9]+-ci\.[0-9]+$'

die() {
    echo "::error::$1 Nothing was deleted." >&2
    exit 1
}

[[ $KEEP =~ ^[1-9][0-9]*$ ]] || die "KEEP must be 1 or more, not '$KEEP'."
[[ $MAX_DELETE =~ ^[1-9][0-9]*$ ]] || die "MAX_DELETE must be 1 or more, not '$MAX_DELETE'."

# The ci versions that stay: the newest builds on the feed.
declare -A keep_versions=()

# The packages this repository publishes.
cd "$(dirname "$0")/../.."
mapfile -t packages < <(grep -rhoE '<PackageId>FatzMedia\.[^<]+' Audio/bindings/dotnet/src Video --include='*.csproj' | sed 's/<PackageId>//' | sort -u)
[ ${#packages[@]} -gt 0 ] || die "No FatzMedia packages were found in the projects."

# Decide everything first, so that a failure part-way through listing deletes nothing.
listed=()
declare -A versions=()
errors=$(mktemp)
trap 'rm -f "$errors"' EXIT
for package in "${packages[@]}"; do
    if ! rows=$(gh api --paginate "orgs/$OWNER/packages/nuget/$package/versions?per_page=100" \
        --jq '.[] | [.created_at, (.id | tostring), .name] | @tsv' 2> "$errors"); then
        grep -q 'HTTP 404' "$errors" || die "Could not list the versions of $package: $(cat "$errors")."
        echo "$package: not found on the feed, skipped."
        continue
    fi
    listed+=("$package")
    versions[$package]=$(tr -d '\r' <<< "$rows" | sort -t $'\t' -k1,1r -k2,2nr) # newest first

    ci=0
    while IFS=$'\t' read -r _ _ name; do
        [[ $name =~ $ci_pattern ]] || continue
        ci=$((ci + 1))
        [ "$ci" -le "$KEEP" ] || break
        keep_versions[$name]=1
    done <<< "${versions[$package]}"
done
[ ${#listed[@]} -gt 0 ] || die "None of the packages could be found on the feed."

plan=()
audio_plan=() # deleted last: the other packages depend on it, so a run that stops early breaks no build it left
for package in "${listed[@]}"; do
    total=0
    ci=0
    delete=()
    while IFS=$'\t' read -r _ id name; do
        [ -n "$id" ] || continue
        total=$((total + 1))
        [[ $name =~ $ci_pattern ]] || continue
        ci=$((ci + 1))
        [ -z "${keep_versions[$name]:-}" ] || continue
        delete+=("$name")
        if [ "$package" = FatzMedia.Audio ]; then
            audio_plan+=("$package $id $name")
        else
            plan+=("$package $id $name")
        fi
    done <<< "${versions[$package]}"

    echo "$package: $total versions ($ci ci), ${#delete[@]} to delete${delete:+: ${delete[*]}}"
done
plan+=(${audio_plan[@]+"${audio_plan[@]}"})

if [ "$DRY_RUN" != "false" ]; then
    echo "Dry run: ${#plan[@]} versions would be deleted. Nothing was deleted."
    exit 0
fi

deleted=0
for entry in ${plan[@]+"${plan[@]:0:MAX_DELETE}"}; do
    read -r package id name <<< "$entry"
    gh api --silent -X DELETE "orgs/$OWNER/packages/nuget/$package/versions/$id" || {
        echo "::error::Could not delete $package $name after deleting $deleted versions." >&2
        exit 1
    }
    deleted=$((deleted + 1))
    sleep 1 # GitHub limits how fast one token may change things
done
[ "$deleted" -eq "${#plan[@]}" ] || echo "$((${#plan[@]} - deleted)) more are left for the next run."
echo "Deleted $deleted versions. GitHub can restore a deleted version for 30 days."
