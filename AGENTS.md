# AGENTS.md — SPCCSHelpers

Guidance for AI agents (and humans) working in this repository. Read this before changing code, tests, CI or
dependencies. README.md is the consumer-facing doc; this file covers internals, behaviour quirks and workflow.

## 1. What this repository is

`SPCCSHelpers` is a **NuGet class library** (package id `SPCCSHelpers`, owner EMQ2) of cross-cutting helpers for
"SPC Common Services" ASP.NET Core apps: AWS access (SSM Parameter Store, KMS, Secrets Manager, S3, CloudWatch
metrics), environment-variable parsing, JWT/JWS, Base64, secure random strings, an HTTP exception type, and an HTTP
helper for calling NDI (Singapore National Digital Identity) / API-gateway endpoints.

There is no service or executable here. Consumers reference the package and register helpers in DI.

```
SPCCSHelpers.sln
├── SPCCSHelpers/                  # the library (multi-targets net10.0 + net8.0)
│   ├── AwsHelperV3.cs             # recommended AWS helper
│   ├── AwsHelperV2.cs             # legacy AWS helper (see §3.2: not usable outside tests)
│   ├── EnvHelper.cs  JwtHelper.cs  NdiHelper.cs  Base64Helper.cs  RngHelper.cs
│   ├── CustomMetrics/             # MetricQueue + CloudwatchMetricsPublisher (BackgroundService) + CustomMetric
│   ├── Exceptions/HttpResponseException.cs
│   └── packages.lock.json         # NuGet lock file (committed, see §6)
├── SPCCSHelpers.Tests/            # xUnit + Moq + coverlet, targets net10.0 only
│   ├── TestUtilities/             # LocalEchoServer, EnvironmentVariableScope, CollectingSink
│   └── test.pfx                   # RSA test cert (password "chef$123", expired 2019 – fine for JWS signing)
├── Directory.Build.props          # enables NuGet lock files (the test project opts out, see §6)
├── .config/dotnet-tools.json      # pinned dotnet-sonarscanner (used by sonarcloud.yml)
└── .github/                       # dependabot.yml + workflows (§5)
```

- Namespaces: `SPCCSHelpers`, `SPCCSHelpers.CustomMetrics`, `SPCCSHelpers.Exceptions`.
- `Nullable` and `ImplicitUsings` are enabled. Logging is **Serilog's static `Log`** (`Log.ForContext<T>()`), not
  `Microsoft.Extensions.Logging`.
- Package version lives in `SPCCSHelpers/SPCCSHelpers.csproj` → `<PackageVersion>`; release notes in
  `<PackageReleaseNotes>`. `<PackOnBuild>true` means every build also produces a `.nupkg`.

## 2. Build, test, coverage

Requires the .NET 10 SDK (CI installs `10.x`; net8.0 targeting pack is fetched automatically).

```bash
dotnet restore --locked-mode          # what CI does; plain `dotnet restore` if you changed a PackageReference
dotnet build --no-restore
dotnet test --no-build                # full suite, includes tests that call httpbin.org
dotnet test --no-build --filter "Category!=ExternalNetwork"   # offline suite (what CI gates on)
```

CI coverage gate (same command as `.github/workflows/dotnet.yml`; fails under 80% line or branch):

```bash
dotnet test --no-build --filter "Category!=ExternalNetwork" \
  /p:CollectCoverage=true /p:CoverletOutputFormat=cobertura \
  /p:Threshold=80 "/p:ThresholdType=\"line,branch\"" /p:ThresholdStat=total
```

Current numbers (offline suite, 208 tests): ~95% line, ~94% branch. The full suite (233 tests) takes ~60 s, most of
it the CloudWatch publisher tests waiting for its 5 s timer.

Known build warnings that are pre-existing and expected: `SYSLIB0023` (RngHelper uses the obsolete
`RNGCryptoServiceProvider`), `SYSLIB0051` (legacy serialization ctor in `HttpResponseException`), and NuGet audit
warnings for transitive `Microsoft.Bcl.Cryptography` (via `Microsoft.IdentityModel.Tokens`) and
`System.Formats.Cbor` (via `AWSSDK.Extensions.CborProtocol`).

## 3. Component behaviour and nuances

### 3.0 Cross-cutting rule: configuration is read at construction time

`AwsHelperV3`, `AwsHelperV2`, `MetricQueue` and `CloudwatchMetricsPublisher` read environment variables in **field
initialisers**. Changing an env var after the object exists has no effect on it. Consumers register these as
singletons, so env must be set before the DI container resolves them. Exceptions: `GetBasicAwsCredentials()` (AWS
keys) and `GetUniqueInstanceName()` (`APP_ID`/`HOSTNAME`) read env on every call; `NdiHelper` reads env per call.
Tests rely on this — always set env (via `EnvironmentVariableScope`) **before** constructing the object under test.

### 3.1 AwsHelperV3 (recommended)

- **Region is hard-coded** to `ap-southeast-1` for every client. There is no override.
- **Constructors**: `AwsHelperV3()` for real use; `AwsHelperV3(s3, kms, sm, ssm, cw)` sets `_testMode = true` and
  every `GetXClient()` returns the injected client. That 5-arg constructor is public and is how all tests mock AWS.
- **Credential precedence** (first match wins, decided per client creation):
  1. `AWS_PROFILE_NAME` set → `CredentialProfileStoreChain.TryGetAWSCredentials` (shared credentials file);
     unknown profile throws `AmazonServiceException("Failed to get AWS credentials")`.
  2. `AWS_EKS_SA=true` → `AssumeRoleWithWebIdentityCredentials.FromEnvironmentVariables()` then
     `STS GetSessionToken`, blocked synchronously with `.Wait()` (failures surface as `AggregateException`).
  3. `AWS_BASIC_AUTH=true` → `AWS_ACCESS_KEY_ID`/`AWS_SECRET_ACCESS_KEY`; missing/empty throws
     `AmazonServiceException("Failed to get basic AWS Credentials")`.
  4. Otherwise the SDK default chain (`new AmazonXClient(region)`).
- **A new AWS client is created on every call** (and in EKS mode, a new STS session per call). Only SSM clients and
  the CloudWatch client in `PushMetric(List<MetricDatum>, ...)` are disposed (`using`); S3, KMS and Secrets Manager
  clients are not. In test mode those `using` blocks dispose the injected mock.
- **Parameter Store**
  - `GetStringFromParameterStore(name)` → value, or `null` if `Parameter` is null. SSM exceptions propagate.
  - `GetStringFromParameterStoreSecureString(name, withDecryption)`: `true` → SSM decrypts and KMS is not called.
    `false` → value is Base64-decoded and sent to KMS `Decrypt` with `KeyId = KMS_KEY_ID` and
    `EncryptionContext = { "PARAMETER_ARN": <parameter ARN> }` (required for SecureString ciphertext); returns UTF-8.
    Non-Base64 values throw `FormatException`.
  - `GetSecureStringFromParameterStore(name)` → same KMS flow, returns a `System.Security.SecureString`.
- **S3**
  - `GetFileFromS3(key[, bucket])` → bytes; default bucket `S3_BUCKET_NAME`; S3 errors propagate.
  - `PutFileToS3(bytes, key[, contentType = "text/plain"[, bucket]])` → `true` only on HTTP 200; `false` on other
    status or `AmazonS3Exception`. **Other exceptions (e.g. network) propagate.**
  - `GeneratePreSignedS3UrlDownload(key, expiryMin[, bucket])`: the signing call itself is local (no network).
    Throws `AmazonS3Exception` if `expiryMin > 10080` (7 days). **No lower bound**: negative expiry yields an
    already-expired URL. **A null bucket (e.g. `S3_BUCKET_NAME` unset) silently produces a URL with no bucket.**
    Only exceptions from the SDK signing call are swallowed (returns `null`; untested because `GetPreSignedURL` is
    sealed). The S3 client is created **before** that `try`, so credential failures propagate instead: unknown
    profile, missing basic-auth keys, and with `AWS_EKS_SA=true` (no profile) the STS calls made during client
    creation — which are network calls — surface as `AggregateException`.
- **Secrets Manager** `GetSecretFromSecretsManager([name])` deserialises `SecretString` as
  `Dictionary<string,string>` (Newtonsoft). Default name `AWS_SECRET_NAME`. Returns `null` on `IOException` and on
  `ResourceNotFoundException` — **but the catch is bound (via a `using` alias at the top of the file) to
  `Amazon.SimpleSystemsManagement.Model.ResourceNotFoundException`, not the Secrets Manager type**, so a missing
  secret actually throws `Amazon.SecretsManager.Model.ResourceNotFoundException`. Tests pin both behaviours. Invalid
  JSON throws; JSON `null` returns `null`.
- **CloudWatch** `PushMetric` has four overloads; all no-op when `AWS_CUSTOM_METRICS` is not `true`.
  Namespace defaults to `METRICS_NAMESPACE`, else `"App/SPCCSGateway"`; unit defaults to `Count`. The
  `(name, value, ns?, uniqueId?, unit?)` overload adds a single `UniqueIdentifier` dimension
  (`uniqueId ?? GetUniqueInstanceName()`). `PushMetric("x", 1)` binds to that overload. CloudWatch errors propagate.
- `GetUniqueInstanceName()` (static) = `APP_ID` ?? `HOSTNAME` ?? `Environment.MachineName`.
- Logging flags: `AWS_VERBOSE_DEBUG` (step-by-step Debug logs), `AWS_REQUEST_ID_DEBUG`,
  `AWS_RESPONSE_METADATA_DEBUG`, `AWS_PRINT_STACK_TRACE` (only affects `PutFileToS3` failures, and only when verbose
  logging is also on).

**Security-sensitive logging (be careful when touching or enabling):**
- `GetAwsCredentialsSts` logs the STS **access key, secret key and session token** when `AWS_VERBOSE_DEBUG=true`.
- `GetSecretFromSecretsManager` (V2 and V3) logs the raw `SecretString` at **Debug** level unconditionally.
- `NdiHelper` logs all request headers (including `Authorization`, `DPoP`, `x-api-key`) at Debug.

**Worth verifying (not covered by tests):** the EKS path calls STS `GetSessionToken` using whatever the default
credential chain resolves (in IRSA, the web-identity role). AWS documents `GetSessionToken` as requiring long-term IAM
user credentials, so confirm this path works in your clusters before relying on it.

### 3.2 AwsHelperV2 (legacy)

Same Parameter Store / S3 get / Secrets Manager methods as V3 minus pre-signed URLs, uploads, metrics and the extra
credential modes. **Its only constructor takes the four clients and always sets test mode**, so the profile/default
client factories are unreachable for consumers (tests reach them via reflection). Differences from V3: tolerates a
`null` SSM/Secrets Manager response object; Secrets Manager catches only `IOException`. Prefer V3 for new code.

### 3.3 Custom CloudWatch metrics pipeline (`CustomMetrics/`)

DI registration order matters (README): `AddSingleton<AwsHelperV3>()`, `AddSingleton<MetricQueue>()`,
`AddHostedService<CloudwatchMetricsPublisher>()`.

- `CustomMetric`: `required Name`, `required Value`, `Dimensions` (default empty), `Unit` (default `Count`),
  `Timestamp` (default `DateTime.UtcNow` at construction).
- `MetricQueue`: unbounded `Channel<CustomMetric>`. `Enqueue` uses `TryWrite` (never blocks) and **silently drops**
  metrics if `AWS_CUSTOM_METRICS` was not `true` when the queue was constructed. Exposes `Reader`.
  It accepts `null`, but **callers must never enqueue `null` when the publisher is running**: the publisher
  dereferences each metric without a null check, so the next tick throws `NullReferenceException`, `ExecuteAsync`
  exits without flushing its current batch, and with the default `HostOptions.BackgroundServiceExceptionBehavior`
  (`StopHost`) the whole application host stops.
  The README's `EnqueueMetric(name, value, dims)` example does not exist — the API is `Enqueue(CustomMetric)`.
- `CloudwatchMetricsPublisher` (`BackgroundService`, primary ctor `(MetricQueue, AwsHelperV3)`):
  - If `AWS_CUSTOM_METRICS` is not `true`: drains/discards the queue once and exits.
  - Otherwise gets one CloudWatch client for its lifetime and ticks every **5 s** (`PeriodicTimer`); each tick
    drains the whole queue, flushing every **1000** metrics (CloudWatch per-request limit) and once more at the end.
  - Dimensions: if a metric has **no** dimensions, `UniqueIdentifier = GetUniqueInstanceName()` is always added. If
    it has dimensions, `UniqueIdentifier` is added only when `METRICS_ALWAYS_INSTANCE_ID` (default `true`) and none is
    present (never duplicated).
  - A failed `PutMetricData` is logged and **the batch is discarded** (no retry). The loop keeps running.
  - **No final flush on shutdown**: metrics queued after the last tick are lost when the host stops.
  - `METRICS_VERBOSE_LOGGING=true` enables Debug logs for each tick.
  - Since .NET 10, `BackgroundService` runs `ExecuteAsync` on a background thread; `StartAsync` returns before any of
    it runs. Tests must poll for effects rather than assume synchronous start-up.

### 3.4 NdiHelper

`CallNdiEndpoint(baseUrl, endpointPath, accessToken, lambdaHeaderMode, isPostMethod = true, dPoPString = null)`
creates a **new `HttpClientHandler` + `HttpClient` per call**, sets `BaseAddress = new Uri(baseUrl)` (invalid URL
throws `UriFormatException` — not caught) and resolves `endpointPath` against it with normal `Uri` rules
(`"/x"` replaces the base path; `"x"` appends under a base ending in `/`).

| lambdaHeaderMode | dPoPString | What is sent |
|---|---|---|
| `true` | `null` | form field `auth=<token>` |
| `true` | set | form fields `auth=<token>`, `auth-use-dpop=<proof>` |
| `false` | `null` | `Authorization: Bearer <token>` |
| `false` | set | `Authorization: DPoP <token>` and header `DPoP: <proof>` |

- POST (default) sends the form body (`application/x-www-form-urlencoded`, possibly empty). GET sends no body, so
  **lambda mode + GET transmits no token at all**.
- `API_GATEWAY_KEY` (non-empty) → `x-api-key` header.
- Returns the response body for **any** status code (callers must inspect it); returns `null` only on
  `HttpRequestException` (DNS failure, refused connection, TLS failure) or `ArgumentNullException`.
- **TLS:** when `ASPNETCORE_ENVIRONMENT` is exactly `"Development"` **or unset/empty** (default), server certificate
  validation is **disabled**. The comparison is case-sensitive (`"development"` keeps validation on), unlike
  `EnvHelper.IsDevelopmentEnvironment()` which is case-insensitive. Make sure production hosts set the variable.

### 3.5 EnvHelper (static)

- `GetString(key)` raw; `GetString(key, default)` treats **null and empty** as unset (whitespace is a value).
- `GetInt/GetLong/GetDouble/GetBool(key)` throw `ArgumentNullException` if unset and parse errors otherwise; the
  `(key, default)` overloads return the default on **any** exception.
- Bools accept only `true`/`false` (case-insensitive, trimmed). `1`, `yes`, `on` fall back to the default.
- `GetDouble` uses the current culture (`"1.5"` parses differently under e.g. `de-DE`).
- `GetStringArr/GetStringList(key, sep = ',')` split and trim, keep empty segments, return `null` if unset/empty.
- `IsDevelopmentEnvironment()` / `IsProductionEnvironment()` read `ASPNETCORE_ENVIRONMENT` (default
  `Development`), case-insensitive; `Staging` is neither.

### 3.6 Small helpers

- `JwtHelper.ValidateJwt(token, params, out claims, out securityToken)` → `true`/`false`; **all** exceptions are
  swallowed (outs set to `null`). `CreateJws(..., X509Certificate2)` signs RS256 (null cert throws);
  `CreateJws(..., SigningCredentials?)` with null credentials yields an **unsigned** (`alg: none`) token. Calling
  `CreateJws()` with no arguments does not compile (both overloads are all-optional → ambiguous); pass the last
  argument explicitly typed.
- `RngHelper.GeneratePassword(n)` returns Base64 of `n` random bytes — length is `4*ceil(n/3)`, **not** `n`.
  Negative `n` throws `OverflowException`.
- `Base64Helper` is UTF-8 + standard (not URL-safe) Base64; invalid input throws `FormatException`.
- `HttpResponseException(statusCode[, customMessage])`: `Message` is
  `"{custom} : HTTP Response Status Code {code}."` or `"HTTP Response Status Code {code}."` when custom is
  null/blank. The protected serialization ctor does not restore `StatusCode`/`CustomMessage`.

### 3.7 Environment variable reference

`KMS_KEY_ID`, `AWS_PROFILE_NAME`, `S3_BUCKET_NAME`, `AWS_SECRET_NAME`, `AWS_EKS_SA`, `AWS_BASIC_AUTH`,
`AWS_ACCESS_KEY_ID`, `AWS_SECRET_ACCESS_KEY`, `AWS_VERBOSE_DEBUG`, `AWS_PRINT_STACK_TRACE`, `AWS_REQUEST_ID_DEBUG`,
`AWS_RESPONSE_METADATA_DEBUG`, `AWS_CUSTOM_METRICS`, `METRICS_NAMESPACE`, `METRICS_VERBOSE_LOGGING`,
`METRICS_ALWAYS_INSTANCE_ID`, `APP_ID`, `HOSTNAME`, `ASPNETCORE_ENVIRONMENT`, `API_GATEWAY_KEY`. The README table
has defaults and purposes; keep it in sync when adding one.

## 4. Testing conventions

- Framework: xUnit 2 + Moq 4 + coverlet. `global using Xunit;` lives in `Usings.cs`.
- **Any test that reads or writes environment variables, Serilog's global logger or `AWSConfigs` must be in
  `[Collection("EnvironmentVariableDependent")]`** (parallelisation disabled for that collection). Use
  `TestUtilities/EnvironmentVariableScope` so values are restored afterwards.
- AWS clients are mocked as concrete classes: `new Mock<AmazonS3Client>(RegionEndpoint.APSoutheast1)` and injected via
  the test-mode constructor. Async SDK methods are virtual and mockable; `AmazonS3Client.GetPreSignedURL` is sealed
  (it signs for real using `AWS_ACCESS_KEY_ID`/`AWS_SECRET_ACCESS_KEY` from env — no network).
- Credential-selection tests run `new AwsHelperV3()` for real and observe the chosen key via the
  `X-Amz-Credential` parameter of a pre-signed URL. The SDK caches `AWS_SHARED_CREDENTIALS_FILE` per process, so
  those tests set `AWSConfigs.AWSProfilesLocation` (and restore it) instead.
- Log assertions: `CollectingSink.InstallAsGlobalLogger()` **before** constructing the helper (loggers are captured
  at construction). Filter with `RenderedMessages(nameof(Type))` because other tests may log concurrently.
- HTTP: `LocalEchoServer` (in-process Kestrel via the `Microsoft.AspNetCore.App` framework reference, no extra
  package) exposes an HTTP and a self-signed HTTPS endpoint, echoes method/path/headers/form as JSON, and serves
  `/status/{code}`. Use it via `IClassFixture<LocalEchoServer>`.
- `NdiHelperTests` hits **httpbin.org** and is tagged `[Trait("Category", "ExternalNetwork")]`; CI and Sonar
  exclude that category. Don't add new tests that need the internet — extend `NdiHelperLocalServerTests` instead.
- Characterisation tests intentionally pin current quirks (e.g. the Secrets Manager `ResourceNotFoundException`
  alias, null bucket pre-signing, case-sensitive `"Development"` in NdiHelper). If you fix one of those behaviours,
  update the matching test and its comment rather than deleting it.
- Publisher tests wait for real 5 s ticks; keep new ones to a single tick where possible.

## 5. CI/CD (.github/workflows)

| Workflow | Trigger | What it does |
|---|---|---|
| `dotnet.yml` | every push / PR | locked restore → build → offline tests with **80% line+branch coverage gate** |
| `sonarcloud.yml` | push to `master`, PRs | Windows; SonarScanner from tool manifest; uploads OpenCover coverage |
| `codeql-analysis.yml` | push/PR to `master`, weekly | CodeQL C# autobuild |
| `main.yml` | push to `release`, manual | locked restore → `dotnet pack -c Release` → push to nuget.org (Trusted Publisher OIDC via `NuGet/login`) and GitHub Packages |
| `release.yml` | tag `vX.Y.Z` | generates changelog, creates GitHub Release, commits `CHANGELOG.md` to `master` |
| `dependabot-automerge.yml` | every PR | `ahmadnassri/action-dependabot-auto-merge` with `secrets.GH_PAT` (expects `.github/auto-merge.yml`, which does not exist, so the action's defaults apply) |

Release flow: work lands on `master` → bump `<PackageVersion>`/`<PackageReleaseNotes>` → merge `master` into
`release` (publishes the package) → push tag `vX.Y.Z` (GitHub Release + changelog).

Commits follow Conventional Commits (`feat:`, `fix:`, `docs:`, `test:`, `ci:`, `build:`, `chore(deps):`,
`refactor:`, `release:`); `CHANGELOG.md` is generated from them — don't edit it by hand.

## 6. Dependencies and supply-chain rules

- **GitHub Actions are pinned to full commit SHAs** with a version comment, e.g.
  `actions/checkout@3d3c42e5aac5ba805825da76410c181273ba90b1 # v7.0.1`. Never introduce a tag/branch reference.
  To add an action: `gh api repos/OWNER/REPO/commits/vX.Y.Z --jq .sha` and use the exact release tag in the comment
  (Dependabot keeps both in sync).
- **NuGet uses a lock file for the library** (`RestorePackagesWithLockFile` in `Directory.Build.props`).
  `SPCCSHelpers/packages.lock.json` records the resolved version and content hash of every direct and transitive
  package. CI restores with `--locked-mode`, so after editing a library `PackageReference` run a normal
  `dotnet restore` and commit the lock file.
- **`SPCCSHelpers.Tests` deliberately has no lock file** (`RestorePackagesWithLockFile=false` in its csproj). It gets
  the library's packages through its `ProjectReference`, and Dependabot only rewrites the lock file of the project it
  bumps, so a test lock file went stale on every library bump (`NU1004` in locked restore). Fixing that needs a commit
  on the Dependabot branch, which stops Dependabot rebasing the PR. Trade-off: test-only packages (xunit, Moq,
  coverlet, ...) are pinned to exact versions but not hash-checked. Don't re-add the lock file.
- Package versions in `.csproj` files are exact (no floating ranges). Keep them that way.
- Tools go in `.config/dotnet-tools.json` (pinned, `rollForward: false`), never `dotnet tool install` without a
  version in a workflow.
- **Dependabot** (`.github/dependabot.yml`): daily `nuget` (root → solution, lock files, tool manifest) and
  `github-actions`, with a **cooldown** of 7 days (14 for NuGet majors) before proposing new versions. Security
  updates are not delayed by cooldown. AWS SDK packages are grouped (`aws-sdk-dependencies`), and so
  are the `github/codeql-action/*` steps (`codeql-action`), which must all run the same version or CodeQL fails.
- Not covered by Dependabot: the SDK channel `10.x` in `setup-dotnet`, and `apt install mono-devel` in `main.yml`.

## 7. Known gaps / follow-up candidates

Not fixed here, flagged for maintainers: secret/token logging (§3.1), `NdiHelper` disabling TLS validation when
`ASPNETCORE_ENVIRONMENT` is unset, per-call `HttpClient` and AWS client creation, sync-over-async `.Wait()` in the EKS
credential path, the Secrets Manager exception alias, lost metrics on shutdown, README drift (target frameworks are
`net10.0;net8.0` and tests run on `net10.0`; `MetricQueue.EnqueueMetric` does not exist; the `HttpResponseException`
sample uses ASP.NET Core `StatusCodes`, which this library does not reference), and the two transitive NuGet
advisories in §2.
