FROM quay.io/keycloak/keycloak:21.1

COPY providers/*.jar /opt/keycloak/providers/

RUN /opt/keycloak/bin/kc.sh build
