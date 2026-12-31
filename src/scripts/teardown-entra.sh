#!/usr/bin/env bash
# Deletes everything setup-entra.sh creates:
#   - the app registrations and their service principals (app roles, consent, assignments and secrets go with them)
#   - the four demo users
#   - the local appsettings.Auth.json files, including copies in build output, and the client secrets in user-secrets
# Safe to re-run: whatever is already gone is skipped.
#
# Requires the Azure CLI, signed in to the target tenant with the same rights as setup-entra.sh.
set -euo pipefail

usage() {
    cat <<EOF
Usage: $0 [--prefix NAME] [--keep-users] [--purge] [--yes]
  --prefix NAME  Display name prefix of the app registrations (default: "eShop Nexus")
  --keep-users   Do not delete the demo users (they are shared by all prefixes)
  --purge        Also delete permanently, instead of leaving the objects restorable for 30 days
  --yes          Do not ask for confirmation
EOF
}

prefix="eShop Nexus"
keep_users=false
purge=false
assume_yes=false
while (( $# > 0 )); do
    case "$1" in
        --prefix) prefix=$2; shift 2 ;;
        --keep-users) keep_users=true; shift ;;
        --purge) purge=true; shift ;;
        --yes) assume_yes=true; shift ;;
        -h|--help) usage; exit 0 ;;
        *) usage >&2; exit 2 ;;
    esac
done

src="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd)"
graph=https://graph.microsoft.com/v1.0
apps=(Inventory Orders Customer Fulfillment Orchestrator Chat)
# alias|display name, as in setup-entra.sh
users=(
    "alice|Alice Manager (Store Manager)"
    "bob|Bob Support (Support Agent)"
    "carol|Carol Warehouse (Warehouse Clerk)"
    "dave|Dave Analyst (Read-only Analyst)"
)

log() { printf '  %s\n' "$*"; }

command -v az >/dev/null || { echo "The Azure CLI (az) is required." >&2; exit 1; }
az account show >/dev/null 2>&1 || { echo "Run 'az login --tenant <tenant> --allow-no-subscriptions' first." >&2; exit 1; }
tenant_id=$(az account show --query tenantId -o tsv)

# Guards against deleting in another tenant than the one the local settings point to.
for file in "$src"/EShop.*/appsettings.Auth.json; do
    [[ -f "$file" ]] || continue
    configured=$(sed -n 's/.*"TenantId": *"\([^"]*\)".*/\1/p' "$file")
    if [[ -n "$configured" && "$configured" != "$tenant_id" ]]; then
        echo "$file is for tenant $configured, but az is signed in to $tenant_id." >&2
        echo "Sign in to that tenant, or delete the file if it is obsolete." >&2
        exit 1
    fi
done

# Prints "kind id label" (tab-separated) for every object that still exists.
find_objects() {
    local app user alias ids id
    for app in "${apps[@]}"; do
        ids=$(az ad app list --filter "displayName eq '$prefix $app'" --query "[].appId" -o tsv)
        for id in $ids; do printf 'app\t%s\t%s\n' "$id" "$prefix $app"; done
    done
    $keep_users && return 0
    for user in "${users[@]}"; do
        alias=${user%%|*}
        ids=$(az ad user list --filter "startswith(userPrincipalName,'nexus-$alias@')" --query "[].id" -o tsv)
        for id in $ids; do printf 'user\t%s\t%s\n' "$id" "nexus-$alias"; done
    done
}

# Prints the IDs of the soft-deleted objects, which only --purge cares about.
find_deleted() {
    local app user alias name kind
    for app in "${apps[@]}"; do
        for kind in servicePrincipal application; do
            az rest --method GET \
                --url "$graph/directory/deletedItems/microsoft.graph.$kind?\$filter=displayName eq '$prefix $app'" \
                --query "value[].id" -o tsv
        done
    done
    $keep_users && return 0
    for user in "${users[@]}"; do
        alias=${user%%|*}; name=${user#*|}
        az rest --method GET --url "$graph/directory/deletedItems/microsoft.graph.user?\$filter=displayName eq '$name'" \
            --query "value[?contains(userPrincipalName, 'nexus-$alias@')].id" -o tsv
    done
}

printf 'Tenant %s\n' "$tenant_id"
objects=$(find_objects)
deleted=""
if $purge; then deleted=$(find_deleted); fi

if [[ -n "$objects$deleted" ]]; then
    printf '\nTo delete\n'
    if [[ -n "$objects" ]]; then
        while IFS=$'\t' read -r kind id label; do log "$kind '$label' ($id)"; done <<<"$objects"
    fi
    if [[ -n "$deleted" ]]; then
        for id in $deleted; do log "soft-deleted object $id (permanently)"; done
    fi
    if ! $assume_yes; then
        answer=""
        read -r -p "Delete these from tenant $tenant_id? [y/N] " answer || true
        [[ "$answer" == [yY] ]] || { echo "Aborted."; exit 1; }
    fi
else
    log "nothing to delete in Entra ID"
fi

if [[ -n "$objects" ]]; then
    printf '\nDeleting\n'
    while IFS=$'\t' read -r kind id label; do
        if [[ "$kind" == app ]]; then
            sp=$(az ad sp list --filter "appId eq '$id'" --query "[0].id" -o tsv)
            if [[ -n "$sp" ]]; then az ad sp delete --id "$sp" </dev/null; fi
            az ad app delete --id "$id" </dev/null
        else
            az ad user delete --id "$id" </dev/null
        fi
        log "deleted $kind '$label'"
    done <<<"$objects"

    # Entra is eventually consistent; wait, so that setup-entra.sh does not find and reuse a deleted object.
    for attempt in 1 2 3 4 5 6 7 8 9 10 11 12; do
        remaining=$(find_objects)
        [[ -z "$remaining" ]] && break
        if (( attempt == 12 )); then
            echo "Some objects are still listed. Run this script again in a few minutes." >&2
            exit 1
        fi
        sleep 10
    done
fi

if $purge; then
    deleted=$(find_deleted)
    for id in $deleted; do
        # Deleting one object can permanently delete a related one, so a failure is checked afterwards.
        az rest --method DELETE --url "$graph/directory/deletedItems/$id" --output none 2>/dev/null || true
    done
    for attempt in 1 2 3 4 5 6; do
        remaining=$(find_deleted)
        [[ -z "$remaining" ]] && break
        if (( attempt == 6 )); then
            echo "Could not purge: $remaining. Check your permissions and run the script again." >&2
            exit 1
        fi
        sleep 10
    done
fi

printf '\nLocal settings\n'
find "$src" -name node_modules -prune -o -name appsettings.Auth.json -type f -print -exec rm -f {} + |
    while read -r file; do log "removed ${file#"$src"/}"; done
if command -v dotnet >/dev/null; then
    # Earlier versions of setup-entra.sh also stored a secret for Orders.
    for project in EShop.Orchestrator EShop.Orders; do
        secrets=$(dotnet user-secrets list --project "$src/$project/$project.csproj" 2>/dev/null || true)
        if grep -q '^AzureAd:ClientSecret = ' <<<"$secrets"; then
            dotnet user-secrets remove AzureAd:ClientSecret --project "$src/$project/$project.csproj" >/dev/null
            log "removed the client secret of $project from user-secrets"
        fi
    done
else
    echo "dotnet not found: client secrets were not removed from user-secrets." >&2
fi

printf '\nDone. Recreate everything with ./src/scripts/setup-entra.sh\n'
