#!/usr/bin/env bash
# Creates (or updates) everything eShop.Nexus needs in a Microsoft Entra ID tenant:
#   - API app registrations for the orchestrator and the Inventory, Orders and Customer MCP servers, with app roles
#   - an SPA registration for the Angular chat client
#   - consent for the orchestrator to call the MCP servers on behalf of users (OBO) and as itself (tool discovery)
#   - consent for Orders to call Inventory and Customer on behalf of users (second OBO hop of the PlaceOrder workflow)
#   - four demo users with different app role assignments
#   - appsettings.Auth.json for every service (git-ignored), read when Auth:Mode=Entra
# Safe to re-run: existing apps, roles, users and assignments are reused.
#
# Requires the Azure CLI, signed in to the target tenant as a user who can create applications and users and grant
# admin consent (e.g. Application Administrator + User Administrator, or Global Administrator):
#   az login --tenant <tenant-id-or-domain> --allow-no-subscriptions
set -euo pipefail

usage() {
    cat <<EOF
Usage: $0 [--prefix NAME] [--password PASSWORD] [--skip-users] [--rotate-secret]
  --prefix NAME        Display name prefix of the app registrations (default: "eShop Nexus")
  --password PASSWORD  Password for newly created demo users (default: generated and printed)
  --skip-users         Do not create users; only assign roles to users that already exist
  --rotate-secret      Create new orchestrator and Orders client secrets even if user-secrets already has them
EOF
}

prefix="eShop Nexus"
password=""
skip_users=false
rotate_secret=false
while (( $# > 0 )); do
    case "$1" in
        --prefix) prefix=$2; shift 2 ;;
        --password) password=$2; shift 2 ;;
        --skip-users) skip_users=true; shift ;;
        --rotate-secret) rotate_secret=true; shift ;;
        -h|--help) usage; exit 0 ;;
        *) usage >&2; exit 2 ;;
    esac
done

src="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd)"
graph=https://graph.microsoft.com/v1.0
azure_cli_app_id=04b07795-8ddb-461a-bbee-02f9e1bf7b46
spa_redirect=http://localhost:4200

command -v az >/dev/null || { echo "The Azure CLI (az) is required." >&2; exit 1; }
az account show >/dev/null 2>&1 || { echo "Run 'az login --tenant <tenant> --allow-no-subscriptions' first." >&2; exit 1; }
tenant_id=$(az account show --query tenantId -o tsv)
domain=$(az rest --method GET --url "$graph/domains" --query "value[?isDefault].id | [0]" -o tsv)
printf 'Tenant %s (%s)\n' "$tenant_id" "$domain"

log() { printf '  %s\n' "$*"; }

graph_patch() { az rest --method PATCH --url "$graph/$1" --headers Content-Type=application/json --body "$2" --output none; }
graph_post() { az rest --method POST --url "$graph/$1" --headers Content-Type=application/json --body "$2" --output none; }

# Prints the appId of the app registration with this display name, creating it if needed.
ensure_app() {
    local name=$1 app_id
    app_id=$(az ad app list --display-name "$name" --query "[0].appId" -o tsv)
    if [[ -z "$app_id" ]]; then
        app_id=$(az ad app create --display-name "$name" --sign-in-audience AzureADMyOrg --query appId -o tsv)
        log "created app '$name' ($app_id)" >&2
    else
        log "found app '$name' ($app_id)" >&2
    fi
    printf '%s' "$app_id"
}

object_id() { az ad app show --id "$1" --query id -o tsv; }

# Prints the service principal object ID of an app, creating the service principal if needed.
ensure_sp() {
    local sp
    sp=$(az ad sp list --filter "appId eq '$1'" --query "[0].id" -o tsv)
    [[ -n "$sp" ]] || sp=$(az ad sp create --id "$1" --query id -o tsv)
    printf '%s' "$sp"
}

# Existing ID of an app role / delegated scope with this value, or a new GUID.
role_id() {
    local id
    id=$(az ad app show --id "$1" --query "appRoles[?value=='$2'].id | [0]" -o tsv)
    [[ -n "$id" ]] && printf '%s' "$id" || uuidgen | tr 'A-Z' 'a-z'
}
scope_id() {
    local id
    id=$(az ad app show --id "$1" --query "api.oauth2PermissionScopes[?value=='$2'].id | [0]" -o tsv)
    [[ -n "$id" ]] && printf '%s' "$id" || uuidgen | tr 'A-Z' 'a-z'
}

# Configures an API: App ID URI api://<appId>, v2 tokens, one delegated scope and the given app roles.
# Each role is "Value|MemberType|Description" with MemberType User or Application.
# PRE_AUTHORIZED (space-separated app IDs) may use the scope without a consent prompt. The scope must exist before
# it can be pre-authorized, so that is a second update with the complete api object.
configure_api() {
    local app_id=$1 scope=$2 scope_description=$3; shift 3
    local roles="" spec value rest member description sid api clients="" client object
    for spec in "$@"; do
        value=${spec%%|*}; rest=${spec#*|}; member=${rest%%|*}; description=${rest#*|}
        roles+="{\"id\":\"$(role_id "$app_id" "$value")\",\"value\":\"$value\",\"displayName\":\"$value\",\"description\":\"$description\",\"allowedMemberTypes\":[\"$member\"],\"isEnabled\":true},"
    done
    sid=$(scope_id "$app_id" "$scope")
    api="\"requestedAccessTokenVersion\": 2, \"oauth2PermissionScopes\": [{
        \"id\": \"$sid\", \"value\": \"$scope\", \"type\": \"User\", \"isEnabled\": true,
        \"adminConsentDisplayName\": \"$scope_description\", \"adminConsentDescription\": \"$scope_description\",
        \"userConsentDisplayName\": \"$scope_description\", \"userConsentDescription\": \"$scope_description\"}]"
    object=$(object_id "$app_id")
    graph_patch "applications/$object" "{\"identifierUris\": [\"api://$app_id\"], \"appRoles\": [${roles%,}], \"api\": {$api}}"
    for client in ${PRE_AUTHORIZED:-}; do clients+="{\"appId\":\"$client\",\"delegatedPermissionIds\":[\"$sid\"]},"; done
    graph_patch "applications/$object" "{\"api\": {$api, \"preAuthorizedApplications\": [${clients%,}]}}"
}

# Tenant-wide (admin) consent for a client service principal to a delegated scope of a resource.
grant_delegated() {
    local client_sp=$1 resource_sp=$2 scope=$3 existing
    existing=$(az rest --method GET --url "$graph/oauth2PermissionGrants?\$filter=clientId eq '$client_sp' and resourceId eq '$resource_sp'" --query "value[0].id" -o tsv)
    if [[ -z "$existing" ]]; then
        graph_post oauth2PermissionGrants "{\"clientId\":\"$client_sp\",\"consentType\":\"AllPrincipals\",\"resourceId\":\"$resource_sp\",\"scope\":\"$scope\"}"
    fi
}

# Assigns an app role of a resource to a principal (user or service principal).
assign_role() {
    local principal_kind=$1 principal=$2 resource_app=$3 resource_sp=$4 value=$5 rid count
    rid=$(az ad app show --id "$resource_app" --query "appRoles[?value=='$value'].id | [0]" -o tsv)
    count=$(az rest --method GET --url "$graph/$principal_kind/$principal/appRoleAssignments" \
        --query "length(value[?appRoleId=='$rid' && resourceId=='$resource_sp'])" -o tsv)
    if [[ "$count" == "0" ]]; then
        graph_post "$principal_kind/$principal/appRoleAssignments" \
            "{\"principalId\":\"$principal\",\"resourceId\":\"$resource_sp\",\"appRoleId\":\"$rid\"}"
    fi
}

printf '\nAPIs\n'
inventory=$(ensure_app "$prefix Inventory")
orders=$(ensure_app "$prefix Orders")
customer=$(ensure_app "$prefix Customer")
fulfillment=$(ensure_app "$prefix Fulfillment")
orchestrator=$(ensure_app "$prefix Orchestrator")
spa=$(ensure_app "$prefix Chat")

discover="Tools.Discover|Application|List the tools of this MCP server (orchestrator tool discovery)."
PRE_AUTHORIZED="$orchestrator $orders" configure_api "$inventory" access_as_user "Access eShop Inventory as the signed-in user" \
    "Inventory.Read|User|Read stock levels." \
    "Inventory.Reserve|User|Reserve and release stock." \
    "$discover"
PRE_AUTHORIZED=$orchestrator configure_api "$orders" access_as_user "Access eShop Orders as the signed-in user" \
    "Orders.Read|User|Read orders." \
    "Orders.Create|User|Create orders." \
    "Orders.Cancel|User|Cancel pending orders." \
    "Orders.Fulfill|User|Advance order status (confirm, ship)." \
    "Orders.Place|User|Place orders with the PlaceOrder workflow (reserve, create, ship, log)." \
    "$discover"
PRE_AUTHORIZED="$orchestrator $orders" configure_api "$customer" access_as_user "Access eShop Customer as the signed-in user" \
    "Customer.Read|User|Read customer profiles." \
    "Customer.Write|User|Create and update customers and log interactions." \
    "Customer.Loyalty|User|Award loyalty points." \
    "$discover"
PRE_AUTHORIZED=$orchestrator configure_api "$fulfillment" access_as_user "Access fulfillment as the signed-in user" \
    "Fulfillment.Read|User|Read delivery options and progress." \
    "Fulfillment.Approve|User|Read and decide warehouse offers." \
    "$discover"
PRE_AUTHORIZED="$spa $azure_cli_app_id" configure_api "$orchestrator" Chat.Access "Chat with the eShop.Nexus agent"

# The orchestrator requests access_as_user (delegated, for OBO) and Tools.Discover (application) on each MCP server.
required=""
for api in "$inventory" "$orders" "$customer" "$fulfillment"; do
    required+="{\"resourceAppId\":\"$api\",\"resourceAccess\":[{\"id\":\"$(scope_id "$api" access_as_user)\",\"type\":\"Scope\"},{\"id\":\"$(role_id "$api" Tools.Discover)\",\"type\":\"Role\"}]},"
done
graph_patch "applications/$(object_id "$orchestrator")" "{\"requiredResourceAccess\":[${required%,}]}"

# Orders hosts the PlaceOrder workflow: it requests access_as_user (delegated, for OBO) on Inventory and Customer.
required=""
for api in "$inventory" "$customer"; do
    required+="{\"resourceAppId\":\"$api\",\"resourceAccess\":[{\"id\":\"$(scope_id "$api" access_as_user)\",\"type\":\"Scope\"}]},"
done
graph_patch "applications/$(object_id "$orders")" "{\"requiredResourceAccess\":[${required%,}]}"

# The chat SPA: redirect sign-in at the Angular dev server; it requests Chat.Access on the orchestrator.
graph_patch "applications/$(object_id "$spa")" "{
    \"spa\": {\"redirectUris\": [\"$spa_redirect\"]},
    \"requiredResourceAccess\": [{\"resourceAppId\":\"$orchestrator\",\"resourceAccess\":[{\"id\":\"$(scope_id "$orchestrator" Chat.Access)\",\"type\":\"Scope\"}]}]
}"

printf '\nService principals and consent\n'
inventory_sp=$(ensure_sp "$inventory")
orders_sp=$(ensure_sp "$orders")
customer_sp=$(ensure_sp "$customer")
fulfillment_sp=$(ensure_sp "$fulfillment")
orchestrator_sp=$(ensure_sp "$orchestrator")
spa_sp=$(ensure_sp "$spa")

grant_delegated "$spa_sp" "$orchestrator_sp" Chat.Access
for pair in "$inventory:$inventory_sp" "$orders:$orders_sp" "$customer:$customer_sp" "$fulfillment:$fulfillment_sp"; do
    api=${pair%%:*}; api_sp=${pair#*:}
    grant_delegated "$orchestrator_sp" "$api_sp" access_as_user
    assign_role servicePrincipals "$orchestrator_sp" "$api" "$api_sp" Tools.Discover
done
log "orchestrator may call the MCP servers on behalf of users and discover their tools"
for api_sp in "$inventory_sp" "$customer_sp"; do
    grant_delegated "$orders_sp" "$api_sp" access_as_user
done
log "Orders may call Inventory and Customer on behalf of users (PlaceOrder)"

printf '\nDemo users\n'
if [[ -z "$password" ]] && ! $skip_users; then
    password="Nexus-$(openssl rand -base64 12 | tr -d '/+=')-1a"
    generated_password=true
fi

# user|display name|roles (Server:Role ...)
users=(
    "alice|Alice Manager (Store Manager)|Inventory:Inventory.Read Inventory:Inventory.Reserve Orders:Orders.Read Orders:Orders.Create Orders:Orders.Cancel Orders:Orders.Fulfill Orders:Orders.Place Customer:Customer.Read Customer:Customer.Write Customer:Customer.Loyalty Fulfillment:Fulfillment.Read Fulfillment:Fulfillment.Approve"
    "bob|Bob Support (Support Agent)|Inventory:Inventory.Read Orders:Orders.Place Orders:Orders.Read Orders:Orders.Cancel Customer:Customer.Read Customer:Customer.Write Customer:Customer.Loyalty Fulfillment:Fulfillment.Read"
    "carol|Carol Warehouse (Warehouse Clerk)|Inventory:Inventory.Read Inventory:Inventory.Reserve Orders:Orders.Read Orders:Orders.Fulfill"
    "dave|Dave Analyst (Read-only Analyst)|Inventory:Inventory.Read Orders:Orders.Read Customer:Customer.Read"
)
created_users=()
for entry in "${users[@]}"; do
    alias=${entry%%|*}; rest=${entry#*|}; display=${rest%%|*}; roles=${rest#*|}
    upn="nexus-$alias@$domain"
    user_id=$(az ad user list --filter "userPrincipalName eq '$upn'" --query "[0].id" -o tsv)
    if [[ -z "$user_id" ]]; then
        if $skip_users; then log "skipping $upn (does not exist)"; continue; fi
        user_id=$(az ad user create --display-name "$display" --user-principal-name "$upn" --password "$password" \
            --force-change-password-next-sign-in false --query id -o tsv)
        created_users+=("$upn")
        log "created $upn"
    else
        log "found $upn"
    fi
    for assignment in $roles; do
        case "${assignment%%:*}" in
            Inventory) app=$inventory; sp=$inventory_sp ;;
            Orders) app=$orders; sp=$orders_sp ;;
            Customer) app=$customer; sp=$customer_sp ;;
            Fulfillment) app=$fulfillment; sp=$fulfillment_sp ;;
        esac
        assign_role users "$user_id" "$app" "$sp" "${assignment#*:}"
    done
    log "  roles: $roles"
done

printf '\nSettings\n'
secret_file="$src/EShop.Orchestrator/appsettings.Auth.json"

# Client secrets live in dotnet user-secrets, never in appsettings files.
get_user_secret() {
    dotnet user-secrets list --project "$src/$1/$1.csproj" 2>/dev/null | sed -n 's/^AzureAd:ClientSecret = //p'
}
set_user_secret() {
    dotnet user-secrets set AzureAd:ClientSecret "$2" --project "$src/$1/$1.csproj" >/dev/null
}

secret=""
if ! $rotate_secret; then
    secret=$(get_user_secret EShop.Orchestrator)
fi
if [[ -z "$secret" ]]; then
    secret=$(az ad app credential reset --id "$orchestrator" --display-name "eshop-nexus-local" --years 1 --append --query password -o tsv)
    log "created a new orchestrator client secret (valid for one year)"
fi
set_user_secret EShop.Orchestrator "$secret"
log "stored the orchestrator client secret in user-secrets"

write_server_settings() {
    cat >"$src/$1/appsettings.Auth.json" <<EOF
{
  "AzureAd": {
    "Instance": "https://login.microsoftonline.com/",
    "TenantId": "$tenant_id",
    "ClientId": "$2"
  }
}
EOF
    log "wrote $1/appsettings.Auth.json"
}
write_server_settings EShop.Inventory "$inventory"
write_server_settings EShop.Customer "$customer"
write_server_settings EShop.Fulfillment "$fulfillment"

# Orders also needs a client secret and the audiences of Inventory and Customer for the PlaceOrder OBO calls.
orders_file="$src/EShop.Orders/appsettings.Auth.json"
orders_secret=""
if ! $rotate_secret; then
    orders_secret=$(get_user_secret EShop.Orders)
fi
if [[ -z "$orders_secret" ]]; then
    orders_secret=$(az ad app credential reset --id "$orders" --display-name "eshop-nexus-local" --years 1 --append --query password -o tsv)
    log "created a new Orders client secret (valid for one year)"
fi
set_user_secret EShop.Orders "$orders_secret"
log "stored the Orders client secret in user-secrets"
cat >"$orders_file" <<EOF
{
  "AzureAd": {
    "Instance": "https://login.microsoftonline.com/",
    "TenantId": "$tenant_id",
    "ClientId": "$orders"
  },
  "Auth": {
    "Servers": {
      "Inventory": "api://$inventory",
      "Customer": "api://$customer"
    }
  }
}
EOF
chmod 600 "$orders_file"
log "wrote EShop.Orders/appsettings.Auth.json "

cat >"$secret_file" <<EOF
{
  "AzureAd": {
    "Instance": "https://login.microsoftonline.com/",
    "TenantId": "$tenant_id",
    "ClientId": "$orchestrator",
    "SpaClientId": "$spa"
  },
  "Auth": {
    "Scope": "api://$orchestrator/Chat.Access",
    "Servers": {
      "Inventory": "api://$inventory",
      "Orders": "api://$orders",
      "Fulfillment": "api://$fulfillment",
      "Customer": "api://$customer"
    }
  }
}
EOF
chmod 600 "$secret_file"
log "wrote EShop.Orchestrator/appsettings.Auth.json (git-ignored)"

printf '\nDone. Start the demo with Entra ID auth:\n  Demo__Auth=Entra dotnet run --project src/EShop.AppHost\n'
printf 'Sign in at %s as nexus-alice|bob|carol|dave@%s.\n' "$spa_redirect" "$domain"
if [[ ${#created_users[@]} -gt 0 && "${generated_password:-false}" == true ]]; then
    printf 'Password of the new users: %s\n' "$password"
fi
printf 'Console client: az login as a demo user, then the client gets a token with az account get-access-token.\n'
