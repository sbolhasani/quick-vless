# Routing profiles — compatibility spike (PR 0)

Status: **open / not approved for activation**. The compatibility test is part of the existing .NET test project. Source findings below are not execution evidence.
The probe must pass before its results can be used to approve later stages.

## Baseline and fork deployment blocker

Target: sbolhasani/quick-vless main at `2bffdb37e252b5b3efc1e8a3164c678f994fc7c8`.
The plan references upstream `9d845dd2ffce3cf0eb5a7cfa353c4f3979f847fb`.
GitHub compare reports one upstream commit ahead and zero behind; differences are
.devcontainer files, Dependabot and .gitignore only.

The installer defaults EASY_XRAY_RAW_ROOT to hamidmayeli/quick-vless and the
Compose file pulls hamidmayeli/quick-vless and hamidmayeli/quick-vless-caddy.
The publish workflow also targets upstream Docker Hub images. PR 1 must settle
fork deployment origin and image publishing/registry credentials before enabling
routing; do not assume access to the upstream namespace or publish there.
Existing installs need an explicit migration path for the image origin.

## Source findings (not execution evidence)

- Candidate Core: Xray-core v26.11.9, candidate image
  teddysun/xray:26.11.9. A tag alone is not an immutable pin. Capture the
  multi-platform manifest digest, verify amd64/arm64 binaries and use the same
  manifest in Compose and the app Dockerfile. Installed server versions are unknown.
- XrayRuntimeConfigBuilder currently inserts email=Secret and hashes all config
  except clients. XrayRuntime observes Enabled changes only; it discards some
  bool RPC results. MetricsCollectorService maps current and retired secrets.
  XrayBinaryConfigTester currently treats missing executable as success.
- v26.11.9 router condition.go supports regexp: but silently ignores invalid
  regexes. Generate anchored, validated patterns, not user-supplied regex.
  Router.ReloadRules builds new rules before storing them; DomainStrategy
  is set in Init, not reloaded. A successful RPC alone is insufficient.
- Core matcher caches include file names in the keys. Immutable ext: names are
  a candidate solution, not a proven memory or activation contract.
- The current updater pulls all images and recreates containers; app-only
  upgrades and legacy deployments need an explicit capability/version gate.
- For an IPOnDemand rule, earlier IP matching may trigger DNS before later
  domain rules. Treat resolution behavior and latency as a compatibility test,
  not as a guarantee derived from configuration validation.

## Running the isolated probe

On a disposable native Linux amd64 or arm64 runner with Docker and the existing .NET SDK:

```sh
docker pull teddysun/xray:26.11.9
docker buildx imagetools inspect teddysun/xray:26.11.9
work="$(mktemp -d)"
container="$(docker create teddysun/xray:26.11.9)"
docker cp "$container:/usr/bin/xray" "$work/xray"
docker rm "$container"
chmod +x "$work/xray"
XRAY_TEST_BINARY="$work/xray" dotnet test management-app/backend/API.Tests/API.Tests.csproj --filter FullyQualifiedName~RoutingCompatibilityTests
rm -rf "$work"
```

The test uses the pinned Xray CLI to replace rules and the existing .NET gRPC
client to query actual routing results. It checks profile isolation, synthetic
domain/IP DAT fixtures, live replacement, duplicate-tag rejection and rollback
with the same process. Ordinary unit tests do not need the binary.
This is synthetic TestRoute evidence, not proof of actual transport sniffing
or memory behavior on production GeoData. Measure memory separately using real
datasets on the intended deployment.

## Remaining PR 0 gates

- Run the probe on both supported architectures, record digest and outputs.
- Actual VLESS flows: UUID/email propagation, old/new user counters and
  HandlerService removal, HTTP/TLS/QUIC sniffing, TCP/UDP, DNS, ECH limitations,
  Vision and SSH/SMTP latency. Test all five stock templates.
- Test failed/missing DAT tags and real upstream catalog, verify source licenses,
  release consistency/checksums and peak RSS at deployment's 512 MB budget.
  Synthetic VmHWM is not a substitute for real datasets or validator+server overlap.
- Verify concurrent route requests during replacement, restart and reconciliation
  behavior, and record a final decision on immutable filenames vs fallback.
- Confirm deployment registry/image origin and actual installed Core version.
  Do not advance the release gate while these items remain open.

References: [Core router](https://github.com/XTLS/Xray-core/blob/v26.11.9/app/router/router.go),
[matcher](https://github.com/XTLS/Xray-core/blob/v26.11.9/app/router/condition.go),
[RPC](https://github.com/XTLS/Xray-core/blob/v26.11.9/app/router/command/command.proto),
[domain cache](https://github.com/XTLS/Xray-core/blob/v26.11.9/common/geodata/domain_matcher.go),
[IP cache](https://github.com/XTLS/Xray-core/blob/v26.11.9/common/geodata/ip_matcher.go).
