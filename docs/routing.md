# Routing Profiles — integration draft

Routing is independent of the VLESS connection profile. Default is unrestricted;
custom profiles replace it. Always block applies even in disabled mode.

## Test deployment only

Build the final stacked branch (not main), publish private test images or build
locally, prepare the GeoData staging directory, and set XRAY_ROUTING_ENABLED=true
in the test deployment environment. The flag defaults to false until the release
gate passes. The app checks launcher protocol, both Core version strings, assets,
config validation, routing rule list and inbound user state before advertising
routing readiness. The backend stages data independently of activation.

A durable pending journal holds the previous users, profiles, config, settings
selection and active GeoData marker. A failed operation or startup reconciliation
restores that snapshot and requests a controlled restart. Do not delete the journal
or hold marker merely to make an unhealthy deployment start. Protect the runtime
directory: its configs and journal contain credentials.

## Not yet validated / release blockers

- Build and all tests have not run in the authoring environment. The eight stacked
  draft PRs are not release approval.
- Verify candidate Core tag/digest on amd64 and arm64, package availability,
  installer idempotency and migration. Same tag is not an immutable pin.
- Verify Xray CLI JSON rule list, GetInboundUsers account identity/flow, ext:routing/
  resolution and actual TestRoute/traffic behavior. No runtime behavioral probe is
  wired into each commit yet. Test all five transports, DNS, sniffing and whitelist
  caveats. Measure peak RAM with real DATs.
- The journal/restart handshake is a candidate design: test crash at each write,
  launcher restart during RPC, rollback failure, startup with missing assets,
  image-only upgrade and first-install recovery. Check counter reset and durable
  usage storage; draining cannot guarantee lossless accounting across crashes.
- GeoData watcher accepts staged candidates and preserves the prior manifest on
  rollback; generation garbage collection and
  behavioral validation of real datasets remain incomplete. Do not delete
  referenced generations. Friendly category mapping and license review pending.
- Mock authorization and assignments are only a UI fixture; real API role and
  ownership tests are required. No database management UI is provided.
- Do not merge or deploy until remaining acceptance matrix is resolved.

## Test commands

```sh
cd management-app/backend
dotnet test OutlineManager.slnx
cd ../frontend
pnpm install --frozen-lockfile
pnpm lint
pnpm build
cd ../e2e
pnpm install
pnpm exec playwright install chromium
pnpm test
```

Run the last command against the configured test backend. See [compatibility tests](routing-compatibility.md) for the opt-in real Xray test. Test the full matrix in
the supplied routing plan, including API scope, missing vs null assignment,
Default deletion, partial multi-inbound failures, secret rotation, concurrent
quota enforcement, GeoData no-change/corruption/removal of referenced categories,
connection-profile switches and rollback. Record PID before and after ordinary
profile and user changes; it must stay unchanged on successful live operations.
