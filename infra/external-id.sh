#!/usr/bin/env bash
# Configures an existing Microsoft Entra External ID tenant for Odoo Invoice Intake through Microsoft Graph.
# Sign in to that tenant first:  az login --tenant <tenant id> --allow-no-subscriptions
#
#   infra/external-id.sh apps <site url>          API and site app registrations, admin consent
#   infra/external-id.sh flow                     sign-in only user flow (no sign-up) for the site
#   infra/external-id.sh mfa                      prints the MFA steps for the admin center
#   infra/external-id.sh user <email> <Member|Admin> [display name]
#
# Every step looks up what exists before creating, so it can be run again. No secret is created or
# printed: a new user's password is random and discarded; the user sets one with "Forgot password".
set -euo pipefail

graph=https://graph.microsoft.com/v1.0
api_name='Odoo Invoice Intake API'
site_name='Odoo Invoice Intake'
flow_name='Odoo Invoice Intake sign-in'
policy_name='Odoo Invoice Intake MFA'
member_role=8d3b6f0e-4b9a-4d47-9f7e-2c1a5e0c9a01
admin_role=1f6f2c3a-7d0b-4e8f-bb7e-5a9c2d4e6f02
scope_id=4c8a9e2d-1b3f-4a6e-9d7c-0e5f2a1b3c03
graph_app=00000003-0000-0000-c000-000000000000
openid=37f7f235-527c-4136-accd-4a02d197296e
offline_id=7427e0e9-2fba-42fe-b0c0-848c9e6a8182

call() { az rest --only-show-errors --headers Content-Type=application/json "$@"; }
app_id_by_name() { call --method get --url "$graph/applications?\$filter=displayName eq '$1'" --query 'value[0].appId' -o tsv; }
sp_id() { call --method get --url "$graph/servicePrincipals(appId='$1')" --query id -o tsv 2>/dev/null || true; }
ensure_sp() {
  local id; id=$(sp_id "$1")
  [ -n "$id" ] || id=$(call --method post --url "$graph/servicePrincipals" --body "{\"appId\":\"$1\"}" --query id -o tsv)
  echo "$id"
}
tenant() { call --method get --url "$graph/organization" --query 'value[0].[id, verifiedDomains[?isInitial].name | [0]]' -o tsv | paste -sd ' ' -; }

apps() {
  local site=${1:?site url}; site=${site%/}
  local api; api=$(app_id_by_name "$api_name")
  if [ -z "$api" ]; then
    api=$(call --method post --url "$graph/applications" --query appId -o tsv --body "$(jq -n \
      --arg name "$api_name" --arg member "$member_role" --arg admin "$admin_role" --arg scope "$scope_id" '{
        displayName: $name, signInAudience: "AzureADMyOrg",
        api: { requestedAccessTokenVersion: 2, oauth2PermissionScopes: [{
          id: $scope, value: "access", type: "Admin", isEnabled: true,
          adminConsentDisplayName: "Use Odoo Invoice Intake", adminConsentDescription: "Use the Odoo Invoice Intake API as the signed-in user." }] },
        appRoles: [
          { id: $member, value: "Member", displayName: "Membro", description: "Uploads, reviews and reads invoices.", allowedMemberTypes: ["User"], isEnabled: true },
          { id: $admin, value: "Admin", displayName: "Administrador", description: "Member, and deletes folders.", allowedMemberTypes: ["User"], isEnabled: true } ] }')")
    call --method patch --url "$graph/applications(appId='$api')" --body "{\"identifierUris\":[\"api://$api\"]}"
  fi
  # Users without a role still sign in; the API answers 403 and the site says who to ask.
  local api_sp; api_sp=$(ensure_sp "$api")

  local spa; spa=$(app_id_by_name "$site_name")
  local body; body=$(jq -n --arg name "$site_name" --arg redirect "$site/authentication/login-callback" \
    --arg api "$api" --arg scope "$scope_id" --arg graph "$graph_app" --arg openid "$openid" --arg offline "$offline_id" '{
      displayName: $name, signInAudience: "AzureADMyOrg",
      spa: { redirectUris: [$redirect] },
      requiredResourceAccess: [
        { resourceAppId: $api, resourceAccess: [{ id: $scope, type: "Scope" }] },
        { resourceAppId: $graph, resourceAccess: [{ id: $openid, type: "Scope" }, { id: $offline, type: "Scope" }] } ] }')
  if [ -z "$spa" ]; then
    spa=$(call --method post --url "$graph/applications" --body "$body" --query appId -o tsv)
  else
    call --method patch --url "$graph/applications(appId='$spa')" --body "$body"
  fi
  local spa_sp; spa_sp=$(ensure_sp "$spa")
  local graph_sp; graph_sp=$(sp_id "$graph_app")

  grant "$spa_sp" "$api_sp" access
  grant "$spa_sp" "$graph_sp" 'openid offline_access'

  read -r tid domain < <(tenant)
  local sub=${domain%%.*}
  echo "AUTH_AUTHORITY=https://$sub.ciamlogin.com/$tid/v2.0"
  echo "AUTH_CLIENT_ID=$spa"
  echo "AUTH_API_SCOPE=api://$api/access"
  echo "API audience (authAudience)=$api"
}

grant() {
  local exists; exists=$(call --method get \
    --url "$graph/oauth2PermissionGrants?\$filter=clientId eq '$1' and resourceId eq '$2'" --query 'value[0].id' -o tsv)
  [ -n "$exists" ] && return 0
  call --method post --url "$graph/oauth2PermissionGrants" \
    --body "{\"clientId\":\"$1\",\"consentType\":\"AllPrincipals\",\"resourceId\":\"$2\",\"scope\":\"$3\"}" >/dev/null
}

flow() {
  local spa; spa=$(app_id_by_name "$site_name")
  [ -n "$spa" ] || { echo "Run 'apps' first"; exit 1; }
  local id; id=$(call --method get --url "$graph/identity/authenticationEventsFlows" \
    --query "value[?displayName=='$flow_name'].id | [0]" -o tsv)
  if [ -z "$id" ]; then
    id=$(call --method post --url "$graph/identity/authenticationEventsFlows" --query id -o tsv --body "$(jq -n --arg name "$flow_name" '{
      "@odata.type": "#microsoft.graph.externalUsersSelfServiceSignUpEventsFlow",
      displayName: $name,
      onInteractiveAuthFlowStart: {
        "@odata.type": "#microsoft.graph.onInteractiveAuthFlowStartExternalUsersSelfServiceSignUp",
        isSignUpAllowed: false },
      onAuthenticationMethodLoadStart: {
        "@odata.type": "#microsoft.graph.onAuthenticationMethodLoadStartExternalUsersSelfServiceSignUp",
        identityProviders: [{ id: "EmailPassword-OAUTH" }] } }')")
  fi
  local linked; linked=$(call --method get --url "$graph/identity/authenticationEventsFlows/$id/conditions/applications/includeApplications" \
    --query "value[?appId=='$spa'] | length(@)" -o tsv)
  if [ "$linked" = "0" ]; then
    call --method post --url "$graph/identity/authenticationEventsFlows/$id/conditions/applications/includeApplications" \
      --body "{\"@odata.type\":\"#microsoft.graph.authenticationConditionApplication\",\"appId\":\"$spa\"}" >/dev/null
  fi
  echo "User flow '$flow_name': sign-up off, email and password, linked to the site."
}

mfa() {
  # The Azure CLI token cannot change authentication methods or security defaults, so these steps
  # are done in the Microsoft Entra admin center of the external tenant.
  cat <<'STEPS'
1. Authentication methods: Email OTP on for all users; Microsoft Authenticator OTP and
   third-party software OATH tokens on; SMS off.
2. Overview > Properties > Manage security defaults: off (Conditional Access replaces them).
3. Conditional Access, new policy "Odoo Invoice Intake admins MFA": directory roles Global Administrator,
   all resources, grant "Require multifactor authentication", on.
4. Conditional Access, new policy "Odoo Invoice Intake MFA": all users, the Odoo Invoice Intake application,
   grant "Require multifactor authentication", on.
STEPS
}

user() {
  local email=${1:?email} role=${2:?Member or Admin} name=${3:-$1}
  local role_id; case $role in Member) role_id=$member_role ;; Admin) role_id=$admin_role ;; *) echo "Role is Member or Admin"; exit 1 ;; esac
  read -r _ domain < <(tenant)
  local id; id=$(call --method get \
    --url "$graph/users?\$filter=identities/any(i:i/issuer eq '$domain' and i/issuerAssignedId eq '$email')" --query 'value[0].id' -o tsv)
  if [ -z "$id" ]; then
    local password; password="$(openssl rand -base64 30)Aa1!"
    id=$(call --method post --url "$graph/users" --query id -o tsv --body "$(jq -n --arg name "$name" --arg email "$email" \
      --arg domain "$domain" --arg password "$password" '{
        displayName: $name, accountEnabled: true, mail: $email,
        identities: [{ signInType: "emailAddress", issuer: $domain, issuerAssignedId: $email }],
        passwordProfile: { password: $password, forceChangePasswordNextSignIn: false },
        passwordPolicies: "DisablePasswordExpiration" }')")
    unset password
  fi
  local api; api=$(app_id_by_name "$api_name")
  local api_sp; api_sp=$(sp_id "$api")
  local has; has=$(call --method get --url "$graph/users/$id/appRoleAssignments" \
    --query "value[?resourceId=='$api_sp' && appRoleId=='$role_id'] | length(@)" -o tsv)
  if [ "$has" = "0" ]; then
    call --method post --url "$graph/users/$id/appRoleAssignments" \
      --body "{\"principalId\":\"$id\",\"resourceId\":\"$api_sp\",\"appRoleId\":\"$role_id\"}" >/dev/null
  fi
  echo "$email has the role $role. First sign-in: 'Forgot password' sets the password."
}

case ${1:-} in
  apps) apps "${2:-}" ;;
  flow) flow ;;
  mfa) mfa ;;
  user) shift; user "$@" ;;
  *) sed -n '2,10p' "$0"; exit 1 ;;
esac
