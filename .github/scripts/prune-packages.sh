#!/usr/bin/env bash
# Deletes old ci builds of the FatzMedia NuGet packages from GitHub Packages (NUGET.md, "Cleaning up old versions").
#
#   bash .github/scripts/prune-packages.sh <app-folder>...
#
# Each <app-folder> holds an app's *.props and *.csproj, read for the FatzMedia version it pins. Only x.y.z-ci.N versions
# are ever deleted, never the newest KEEP of a package and never a pinned one. Anything unreadable stops the run before
# the first deletion.
#
#   DRY_RUN   "false" deletes; anything else only lists (default)
#   KEEP      newest ci builds kept per package (default 10)
#   OWNER     the organisation that holds the packages (default FatzBomb)
#   GH_TOKEN  the token gh lists and deletes with
set -euo pipefail

DRY_RUN=${DRY_RUN:-true}
KEEP=${KEEP:-10}
OWNER=${OWNER:-FatzBomb}
version_pattern='^[0-9]+\.[0-9]+\.[0-9]+(-[0-9A-Za-z.-]+)?$'
ci_pattern='^[0-9]+\.[0-9]+\.[0-9]+-ci\.[0-9]+$'

die() {
    echo "::error::$1 Nothing was deleted." >&2
    exit 1
}

[ $# -gt 0 ] || die "No app folders were given, so no pins could be read."
[[ $KEEP =~ ^[1-9][0-9]*$ ]] || die "KEEP must be 1 or more, not '$KEEP'."

# The versions the apps pin.
pins=()
for app in "$@"; do
    [ -d "$app" ] || die "The app folder $app does not exist."
    found=()
    uses_property=false
    while IFS= read -r file; do
        text=$(tr '\r\n' '  ' < "$file")

        while IFS= read -r value; do
            [ -n "$value" ] || continue
            [[ $value =~ $version_pattern ]] || die "Cannot read FatzMediaVersion '$value' in $file."
            found+=("$value")
        done < <(grep -oE '<FatzMediaVersion[^>]*>[^<]*' <<< "$text" | sed 's/.*>//; s/^ *//; s/ *$//' || true)

        # A version written on the reference itself, not through the property.
        while IFS= read -r element; do
            [ -n "$element" ] || continue
            value=$(sed -nE 's/.* (Version|VersionOverride)="([^"]*)".*/\2/p' <<< "$element")
            if [ "$value" = '$(FatzMediaVersion)' ]; then
                uses_property=true
            elif [[ $value =~ $version_pattern ]]; then
                found+=("$value")
            else
                die "Cannot read the version of a FatzMedia reference in $file: $element."
            fi
        done < <(grep -oE '<Package(Reference|Version) [^>]*(Include|Update)="FatzMedia\.[^>]*>' <<< "$text" || true)
    done < <(find "$app" -type f \( -name '*.props' -o -name '*.csproj' \) -not -path '*/bin/*' -not -path '*/obj/*')

    [ ${#found[@]} -gt 0 ] || die "No FatzMedia version pin was found in $app."
    echo "Pinned by $(basename "$app"): $(printf '%s\n' "${found[@]}" | sort -u | paste -sd ' ' -)$($uses_property && echo ' (FatzMediaVersion)' || true)"
    pins+=("${found[@]}")
done

# The packages this repository publishes.
cd "$(dirname "$0")/../.."
mapfile -t packages < <(grep -rhoE '<PackageId>FatzMedia\.[^<]+' Audio/bindings/dotnet/src Video --include='*.csproj' | sed 's/<PackageId>//' | sort -u)
[ ${#packages[@]} -gt 0 ] || die "No FatzMedia packages were found in the projects."

# Decide everything first, so that a failure part-way through listing deletes nothing.
plan=()
listed=0
errors=$(mktemp)
trap 'rm -f "$errors"' EXIT
for package in "${packages[@]}"; do
    if ! rows=$(gh api --paginate "orgs/$OWNER/packages/nuget/$package/versions?per_page=100" \
        --jq '.[] | [.created_at, (.id | tostring), .name] | @tsv' 2> "$errors"); then
        grep -q 'HTTP 404' "$errors" || die "Could not list the versions of $package: $(cat "$errors")."
        echo "$package: not found on the feed, skipped."
        continue
    fi
    listed=$((listed + 1))

    total=0
    ci=0
    delete=()
    while IFS=$'\t' read -r _ id name; do
        [ -n "$id" ] || continue
        total=$((total + 1))
        [[ $name =~ $ci_pattern ]] || continue
        ci=$((ci + 1))
        [ "$ci" -gt "$KEEP" ] || continue
        printf '%s\n' "${pins[@]}" | grep -qxF -- "$name" && continue
        delete+=("$name")
        plan+=("$package $id $name")
    done < <(tr -d '\r' <<< "$rows" | sort -t $'\t' -k1,1r -k2,2nr)

    echo "$package: $total versions ($ci ci), ${#delete[@]} to delete${delete:+: ${delete[*]}}"
done
[ "$listed" -gt 0 ] || die "None of the packages could be found on the feed."

if [ "$DRY_RUN" != "false" ]; then
    echo "Dry run: ${#plan[@]} versions would be deleted. Nothing was deleted."
    exit 0
fi

deleted=0
for entry in ${plan[@]+"${plan[@]}"}; do
    read -r package id name <<< "$entry"
    gh api --silent -X DELETE "orgs/$OWNER/packages/nuget/$package/versions/$id" || {
        echo "::error::Could not delete $package $name after deleting $deleted versions." >&2
        exit 1
    }
    deleted=$((deleted + 1))
    sleep 1 # GitHub limits how fast one token may change things
done
echo "Deleted $deleted versions. GitHub can restore a deleted version for 30 days."
