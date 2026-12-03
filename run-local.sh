#!/bin/sh

set -e

echo "Build images"
docker build -t kind.localhost/berg/api:local -f backend/Berg.Api/Dockerfile backend
docker build -t kind.localhost/berg/frontend:local -f frontend/Dockerfile frontend
echo "Transfer berg images"
kind load docker-image --name=berg-dev-cluster kind.localhost/berg/api:local
kind load docker-image --name=berg-dev-cluster kind.localhost/berg/frontend:local

echo "Building handouts and challenge images"
docker build -t kind.localhost/challenges/handouts:local -f challenges/Dockerfile challenges
docker build -t kind.localhost/challenges/example-web-lfi:local -f challenges/example-web-lfi/challenge-src/Dockerfile challenges/example-web-lfi/challenge-src
docker build -t kind.localhost/challenges/example-web-rce:local -f challenges/example-web-rce/challenge-src/Dockerfile challenges/example-web-rce/challenge-src
echo "Transfer handouts and challenge images"
kind load docker-image --name=berg-dev-cluster kind.localhost/challenges/handouts:local
kind load docker-image --name=berg-dev-cluster kind.localhost/challenges/example-web-lfi:local
kind load docker-image --name=berg-dev-cluster kind.localhost/challenges/example-web-rce:local

echo "Installing berg CRDs"
kubectl --context kind-berg-dev-cluster apply --server-side -f https://raw.githubusercontent.com/BergCTF/challenge-instance-controller/v1.1.4/crds/crd.yaml

cd charts/berg
echo "Fetching chart dependencies"
helm dependency update
echo "Uninstalling berg"
helm --kube-context kind-berg-dev-cluster uninstall -n berg berg || echo "Nothing to uninstall"
echo "Installing berg"
cat <<EOF | helm --kube-context kind-berg-dev-cluster install --wait berg . -n berg -f -
gateway:
  domain: berg.localhost
  name: "traefik-gateway"
  namespace: "traefik"
  httpListenerName: "web"
  httpsListenerName: "websecure"
  httpRouteRedirectListenerName: "http-chall"
  httpRouteListenerName: "https-chall"
  tlsRouteListenerName: "tls-chall"
frontend:
  image:
    repository: "kind.localhost/berg/frontend"
    tag: local
handout:
  enabled: false
  image:
    repository: "kind.localhost/challenges/handouts"
    tag: local
berg:
  image:
    repository: "kind.localhost/berg/api"
    imagePullPolicy: IfNotPresent
    tag: local
  domain: berg.localhost
  pullSecretName: ""
  challengeImagePullPolicy: "IfNotPresent"
  challengeInstanceTimeout: "0.00:01:00"
  corsOrigins:
    - "https://berg.localhost"
    - "https://otherfrontend.localhost"
  logLevel:
    Berg.Api: Debug
  postgresql:
    host: "berg-postgresql"
    database: "berg"
    username: "berg"
    password: "password"
  genericOpenId:
    issuer: "https://idp.localhost"
    internalIssuer: "http://idp-mock-identity-provider.mock-idp.svc.cluster.local:8000"
    clientId: "berg-client"
    clientSecret: "berg-client-secret"
    scopes:
      - "profile"
      - "email"
      - "role"
    claims:
      id: "sub"
      name: "name"
      email: "email"
      role: "roles"
  openTelemetry:
    grpc:
      tracingEndpoint: http://uptrace.uptrace.svc.cluster.local:14317
      loggingEndpoint: http://uptrace.uptrace.svc.cluster.local:14317
      metricsEndpoint: http://uptrace.uptrace.svc.cluster.local:14317
  extraEnv:
    - name: OTEL_EXPORTER_OTLP_HEADERS
      value: "uptrace-dsn=http://berg_uptrace_token@uptrace.uptrace.svc.cluster.local:14318?grpc=14317"
    - name: OTEL_EXPORTER_OTLP_COMPRESSION
      value: gzip
    - name: OTEL_EXPORTER_OTLP_METRICS_DEFAULT_HISTOGRAM_AGGREGATION
      value: BASE2_EXPONENTIAL_BUCKET_HISTOGRAM
    - name: OTEL_EXPORTER_OTLP_METRICS_TEMPORALITY_PREFERENCE
      value: DELTA
  ctf:
    start: "$(date --date 'now + 1 minute' -Iseconds)"
    end: "$(date --date 'now + 10 minutes' -Iseconds)"
    teams: true
    allowAnonymousAccess: true
    scoring:
      numSolvesBeforeMinimum: 10
    playerAttributes:
      - name: notifications
        title: Notifications
        description: Do you want to get notified about Berg updates?
        public: false
        required: false
        values:
          - value: "yes"
            title: "Yes"
            description: Receive updates about berg development.
          - value: "no"
            title: "No"
            description: Opt out of notifications.

pages:
  extra:
    path: /extra
    title: Extra
    index: 1
    content: |
      Extra Page Content

controller:
  logLevel: debug
  instanceClass:
    defaultTimeout: "1m"
    gateway:
      name: "traefik-gateway"
      namespace: "traefik"
      domain: "berg.localhost"
    imagePull:
      policy: IfNotPresent
EOF

echo "Deploying example challenges"

cd ../../challenges
./create-challenges-yaml.py
kubectl --context kind-berg-dev-cluster apply -f all-challenges.yaml

tar -czvf example-web-lfi.tar.gz -C example-web-lfi/challenge-handout .
oras push zot.localhost/handouts/example-web-lfi:latest --artifact-type application/vnd.norelect.berg.handout example-web-lfi.tar.gz:application/octet-stream
rm example-web-lfi.tar.gz
