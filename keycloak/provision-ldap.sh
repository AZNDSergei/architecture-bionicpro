set -euo pipefail

KC_BASE="http://keycloak:8080"
REALM="reports-realm"
ADMIN_USER="${KEYCLOAK_ADMIN:-admin}"
ADMIN_PASS="${KEYCLOAK_ADMIN_PASSWORD:-admin}"

echo "[kc-provision] wait for keycloak..."
for i in {1..90}; do
  if curl -fsS "$KC_BASE/realms/master/.well-known/openid-configuration" >/dev/null; then
    break
  fi
  sleep 2
done

echo "[kc-provision] login..."
/opt/keycloak/bin/kcadm.sh config credentials \
  --server "$KC_BASE" --realm master --user "$ADMIN_USER" --password "$ADMIN_PASS"

if ! command -v jq >/dev/null 2>&1; then
  echo "[kc-provision] WARNING: jq not found inside image; some reads may be skipped"
  JQ=0
else
  JQ=1
fi

LDAP_ID=$(/opt/keycloak/bin/kcadm.sh get components -r "$REALM" -q name=ldap-bionicpro | jq -r '.[0].id // empty' 2>/dev/null || echo "")
if [ -z "$LDAP_ID" ]; then
  echo "[kc-provision] create LDAP provider"
  LDAP_ID=$(/opt/keycloak/bin/kcadm.sh create components -r "$REALM" \
    -s name=ldap-bionicpro \
    -s providerId=ldap \
    -s providerType=org.keycloak.storage.UserStorageProvider \
    -s parentId="$REALM" \
    -s "config.vendor=['other']" \
    -s "config.editMode=['READ_ONLY']" \
    -s "config.importEnabled=['true']" \
    -s "config.syncRegistrations=['false']" \
    -s "config.usernameLDAPAttribute=['uid']" \
    -s "config.rdnLDAPAttribute=['uid']" \
    -s "config.uuidLDAPAttribute=['entryUUID']" \
    -s "config.userObjectClasses=['inetOrgPerson,organizationalPerson,person']" \
    -s "config.connectionUrl=['ldap://openldap:389']" \
    -s "config.usersDn=['ou=people,dc=bionicpro,dc=corp']" \
    -s "config.bindDn=['cn=admin,dc=bionicpro,dc=corp']" \
    -s "config.bindCredential=['admin']" \
    -s "config.pagination=['true']" \
    -s "config.useTruststoreSpi=['never']" \
    -s "config.validatePasswordPolicy=['false']" \
    -o)
else
  echo "[kc-provision] LDAP provider exists: $LDAP_ID"
fi

ensure_mapper () {
  local NAME="$1"; shift
  local EXISTS=$(/opt/keycloak/bin/kcadm.sh get components -r "$REALM" -q name="$NAME" -q parentId="$LDAP_ID" | jq -r '.[0].id // empty' 2>/dev/null || echo "")
  if [ -n "$EXISTS" ]; then
    echo "[kc-provision] mapper '$NAME' exists"
  else
    echo "[kc-provision] create mapper '$NAME'"
    /opt/keycloak/bin/kcadm.sh create components -r "$REALM" \
      -s name="$NAME" \
      -s providerType=org.keycloak.storage.ldap.mappers.LDAPStorageMapper \
      -s parentId="$LDAP_ID" "$@"
  fi
}

ensure_mapper firstName \
  -s providerId=user-attribute-ldap-mapper \
  -s "config.user.model.attribute=['firstName']" \
  -s "config.ldap.attribute=['givenName']" \
  -s "config.read.only=['true']" \
  -s "config.always.read.value.from.ldap=['true']"

ensure_mapper lastName \
  -s providerId=user-attribute-ldap-mapper \
  -s "config.user.model.attribute=['lastName']" \
  -s "config.ldap.attribute=['sn']" \
  -s "config.read.only=['true']" \
  -s "config.always.read.value.from.ldap=['true']"

ensure_mapper email \
  -s providerId=user-attribute-ldap-mapper \
  -s "config.user.model.attribute=['email']" \
  -s "config.ldap.attribute=['mail']" \
  -s "config.read.only=['true']" \
  -s "config.always.read.value.from.ldap=['true']"

ensure_mapper roles \
  -s providerId=role-ldap-mapper \
  -s "config.roles.dn=['ou=roles,dc=bionicpro,dc=corp']" \
  -s "config.role.name.ldap.attribute=['cn']" \
  -s "config.role.object.classes=['groupOfNames']" \
  -s "config.membership.ldap.attribute=['member']" \
  -s "config.membership.attribute.type=['DN']" \
  -s "config.mode=['READ_ONLY']" \
  -s "config.user.roles.retrieve.strategy=['LOAD_ROLES_BY_MEMBER_ATTRIBUTE']" \
  -s "config.use.realm.roles.mapping=['true']"

/opt/keycloak/bin/kcadm.sh create "user-storage/$LDAP_ID/sync" -r "$REALM" -s action=triggerFullSync || true

echo "[kc-provision] enable Required Action CONFIGURE_TOTP (defaultAction=true)"
/opt/keycloak/bin/kcadm.sh update "authentication/required-actions/CONFIGURE_TOTP" -r "$REALM" \
  -s enabled=true -s defaultAction=true

echo "[kc-provision] set OTP policy (TOTP, digits=6, period=30)"
/opt/keycloak/bin/kcadm.sh update realms/"$REALM" -s otpPolicyType=totp -s otpPolicyDigits=6 -s otpPolicyPeriod=30 -s otpPolicyAlgorithm=HmacSHA1

echo "[kc-provision] create/update Yandex OIDC identity provider"
YANDEX_CLIENT_ID="${YANDEX_CLIENT_ID:-__PUT_YANDEX_CLIENT_ID__}"
YANDEX_CLIENT_SECRET="${YANDEX_CLIENT_SECRET:-__PUT_YANDEX_CLIENT_SECRET__}"

IDP_ID=$(/opt/keycloak/bin/kcadm.sh get identity-provider/instances -r "$REALM" | jq -r '.[] | select(.alias=="yandex") | .alias' 2>/dev/null || echo "")
if [ "$IDP_ID" != "yandex" ]; then
  /opt/keycloak/bin/kcadm.sh create identity-provider/instances -r "$REALM" -s alias=yandex -s providerId=oidc \
    -s enabled=true \
    -s storeToken=true \
    -s trustEmail=true \
    -s firstBrokerLoginFlowAlias=first broker login \
    -s "config.useJwksUrl=['true']" \
    -s "config.clientId=['$YANDEX_CLIENT_ID']" \
    -s "config.clientSecret=['$YANDEX_CLIENT_SECRET']" \
    -s "config.authorizationUrl=['https://oauth.yandex.ru/authorize']" \
    -s "config.tokenUrl=['https://oauth.yandex.ru/token']" \
    -s "config.userInfoUrl=['https://login.yandex.ru/info?format=json']" \
    -s "config.defaultScope=['login:info login:email openid']" \
    -s "config.backchannelSupported=['false']" \
    -s "config.validateSignature=['false']"
else
  echo "[kc-provision] IdP 'yandex' already exists"
fi

echo "[kc-provision] enable consent and grant broker.read-token to client"

CID=$(/opt/keycloak/bin/kcadm.sh get clients -r "$REALM" -q clientId=bionicpro-auth | jq -r '.[0].id')
/opt/keycloak/bin/kcadm.sh update clients/$CID -r "$REALM" -s consentRequired=true

SCOPES=$(/opt/keycloak/bin/kcadm.sh get clients/$CID/optional-client-scopes -r "$REALM" | jq -r '.[].name')
if ! echo "$SCOPES" | grep -q "^profile$"; then
  PID=$(/opt/keycloak/bin/kcadm.sh get client-scopes -r "$REALM" -q name=profile | jq -r '.[0].id')
  /opt/keycloak/bin/kcadm.sh update clients/$CID/optional-client-scopes/$PID -r "$REALM" || true
fi
if ! echo "$SCOPES" | grep -q "^email$"; then
  EID=$(/opt/keycloak/bin/kcadm.sh get client-scopes -r "$REALM" -q name=email | jq -r '.[0].id')
  /opt/keycloak/bin/kcadm.sh update clients/$CID/optional-client-scopes/$EID -r "$REALM" || true
fi

BROKER_ID=$(/opt/keycloak/bin/kcadm.sh get clients -r "$REALM" -q clientId=broker | jq -r '.[0].id')
/opt/keycloak/bin/kcadm.sh add-roles -r "$REALM" --uclientid bionicpro-auth --cclientid broker --rolename read-token || true

echo "[kc-provision] done."
