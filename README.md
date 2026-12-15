# github-templates

Reusable GitHub Actions workflows (`workflow_call`) and composite actions shared
across repos, to stop CI/CD pipelines drifting from each other every
time one gets a fix the others don't.

## Design principle: templates don't know how many targets exist

A first draft of this had the Terraform template take a JSON list of accounts
as an input. That bakes an assumption into the shared repo -- "there are N
accounts, here's their names" -- that has no reason to stay true, and every
new account would mean editing github-templates instead of just the calling
repo.

Instead every template here handles **one target**: one Terraform root, one
Docker image, one .NET project, one Worker deploy. Multiplicity (accounts,
projects, environments) is a `strategy.matrix` in the *calling* repo's own
workflow file, which calls the template once per matrix entry; this is
native GitHub Actions behaviour, not a workaround. Adding an account is a
one-line diff in the calling repo; github-templates never changes.

## Structure

```
.github/workflows/
  terraform-validate.yml        fmt + validate, one Terraform root
  terraform-deploy.yml          plan/apply, one Terraform root
  docker-build-push.yml         buildx + metadata + push, one image
  dotnet-ci.yml                 restore/build/test, one project or sln
  node-ci.yml                   npm ci + lint/build/test, one package
  helm-deploy.yml               helm upgrade --install, one release
  release-cut.yml               tag, draft release, images built at the tag, deploy zip
  release-publish.yml           flip a validated draft release to published
  dotnet-pack.yml               pack to nupkg, one csproj
  dotnet-nuget-publish.yml      push downloaded nupkgs to a feed
  dotnet-appimage.yml           publish + Velopack AppImage, one project, one runtime
  dotnet-windows.yml            publish + Velopack Setup.exe and portable zip, unsigned, one runtime
  dotnet-macos.yml              publish + Velopack .app as Setup.pkg and portable zip, ad-hoc signed, one runtime
  dotnet-android.yml            publish APK + AAB, optionally signed, one project
  dotnet-ios.yml                publish IPA, optionally App Store signed and sent to TestFlight, one project
  release-upload-assets.yml     attach build artifacts to a draft release
  cloudflare-worker-deploy.yml  wrangler deploy, one target
actions/
  setup-dotnet-cache/           setup-dotnet + NuGet cache, used by the .NET templates
  setup-node-cache/             setup-node + optional npm cache, used by the Node templates
  export-secrets/               named secrets -> masked env vars, used by dotnet-ci and terraform-deploy
  resolve-deploy/               pick and verify the commit a deploy job ships
  next-version/                 next semver from the PRs and commits since the last tag
  build-and-wait/               dispatch the caller's build on a branch or tag and wait for it
  helm-deploy/                  helm upgrade --install, one release, in the caller's own job
tests/
  terraform/     random_pet + terraform_data, S3 remote state in the github-templates bucket on storage.neillans.co.uk
  node-app/      HTTP server with node:test tests and a Dockerfile
  node-worker/   minimal Cloudflare Worker
  dotnet/        class library + xUnit tests, packable
  dotnet-appimage/  console app + vpk tool manifest, packed to an AppImage, a Windows installer and a macOS app
  dotnet-android/   minimal Android app, built unsigned
  dotnet-ios/       minimal iOS app, built unsigned
```

## Self-tests

`test-terraform.yml`, `test-node.yml` and `test-dotnet.yml` call the templates
by local path (`./.github/workflows/...`), so a PR tests its own copy of the
template. Composite actions referenced inside the templates resolve to `@v1`,
so the branch copy of a composite action is only exercised where a test job
uses it by local path.

- Terraform: validate, then plan against the shared test state. Run it
  manually with `apply` to exercise apply. Needs repo secrets
  `TF_STATE_ACCESS_KEY_ID` and `TF_STATE_SECRET_ACCESS_KEY`.
- Node: `node-ci`, a `wrangler deploy --dry-run`, and amd64+arm64 image
  builds through both the QEMU and native-runner paths (no push), with
  build args and a build secret on the QEMU path.
- next-version: `tests/next-version/test.sh` runs the bump rules against
  throwaway repos with a stub `gh`.
- Helm, resolve-deploy, build-and-wait, release-cut, release-publish: no
  self-test; they need a cluster, a registry holding SHA-tagged images, or
  write access to create releases.
- .NET: build, test and pack, plus an AppImage, a Windows installer and a
  macOS app for x64 and arm64, and a debug-signed Android build. Nothing is published.
  Signing has no self-test, because it needs a keystore.
- release-upload-assets: no self-test, for the same reason as release-cut.

## Build and deploy conventions

The deploy actions rely on two conventions set at build time:

- Every image is tagged with the full commit SHA. docker-build-push adds this
  tag by default, alongside `sha-<short>`, the branch and `latest`. Deploys
  always use the full-SHA tag, which never moves.
- The build version is baked into the image as an environment variable, e.g.
  `ARG VERSION` then `ENV APP_VERSION=$VERSION` in the final stage. Use semver,
  optionally with `+<short sha>` build metadata.

A deploy workflow then needs no record of builds beyond the registry: an image
tagged with a commit's SHA exists only if the build for that commit passed.

```yaml
jobs:
  resolve:
    runs-on: ubuntu-latest
    permissions:
      contents: read
      packages: read
    outputs:
      sha: ${{ steps.resolve.outputs.sha }}
      version: ${{ steps.resolve.outputs.version }}
    steps:
      - id: resolve
        uses: aneillans/github-templates/actions/resolve-deploy@v1
        with:
          images: |
            ghcr.io/my-org/my-app-api
            ghcr.io/my-org/my-app-worker
          run_sha: ${{ github.event.workflow_run.head_sha }}
          ref: ${{ inputs.ref }}
          # production takes published release tags or commits on main
          require_branch: ${{ inputs.environment == 'production' && 'main' || '' }}
          require_published: ${{ inputs.environment == 'production' }}
          allow_missing: "true"
          version_env: APP_VERSION
          registry: ghcr.io
          registry_username: ${{ github.actor }}
          registry_password: ${{ secrets.GITHUB_TOKEN }}

  # ... a job using build-and-wait when built is false, then deploy jobs using needs.resolve.outputs.sha as the image tag ...
```

resolve-deploy takes the commit from `run_sha`, then `ref` (a SHA, tag or
branch, in that order, with version tags working as `v1.5.0` or `1.5.0`), then the newest commit on `search_branch` (default
`main`) that has images. It fails if the commit isn't in `require_branch`'s
history, or if a tag has no published release under `require_published`. Missing
images fail too, unless `allow_missing` is set and `ref` names a branch or tag,
which sets `built` to `false`.

Pass `ref` as an input rather than using the "Use workflow from" picker: the
workflow then always runs from the default branch, so redeploying an old tag
doesn't run that tag's old deploy logic. Environment branch policies only check
the picker's ref, so what reaches production is enforced here.

## Releases

Releases are separate from deploys and take three steps:

1. **Cut** (`release-cut`): creates the tag, a draft release with generated
   notes, images built at the tag, and a `<repo>-<tag>-deploy.zip`. GitHub adds
   source archives once the release is published. The zip holds packaged charts
   stamped with the version, `bundle_paths`, `release.env` and `images.txt`.
2. **Validate**: deploy the tag to dev.
3. **Publish** (`release-publish`): flips the draft to published. Production
   refuses the tag until then.

Versions are written `v1.5.0` everywhere, and every input also accepts `1.5.0`.
Without `version`, the cut uses next-version. An existing version needs `force`,
which regenerates the notes, rebuilds the images, replaces the zip and returns a
published release to draft. The tag only moves if `ref` is also set. Rebuilding
overwrites the images' SHA and version tags, so a re-cut changes what those tags
point to. Immutable releases must stay off for `force` to work.

The caller's build workflow needs a `workflow_dispatch` trigger. It builds on
the tag itself, so docker-build-push tags the images with the version and the
full SHA, not `latest`. A cut's job needs `contents: write`, `actions: write`,
`packages: read` and `pull-requests: read`; publish needs `contents: write` and
`packages: read`.

### Releases without images

A desktop app has files to ship rather than images to deploy. Leave `images`,
`bundle_paths`, `charts` and `release_env` empty and the cut only creates the
tag and draft, then dispatches the build at the tag. The build attaches its own
files in a job limited to tag runs, and validation means testing those downloads:

```yaml
jobs:
  version:
    runs-on: ubuntu-latest
    permissions:
      contents: read
      pull-requests: read
    outputs:
      version: ${{ steps.version.outputs.stamp }}
    steps:
      - id: version
        uses: aneillans/github-templates/actions/next-version@v1
        with:
          # a PR's merge commit belongs to no PR, so version from its head; empty on other events
          sha: ${{ github.event.pull_request.head.sha }}

  appimage:
    needs: version
    strategy:
      matrix:
        include:
          - { runtime: linux-x64, runner: ubuntu-24.04 }
          - { runtime: linux-arm64, runner: ubuntu-24.04-arm }
    uses: aneillans/github-templates/.github/workflows/dotnet-appimage.yml@v1
    with:
      project: src/MyApp/MyApp.csproj
      runtime: ${{ matrix.runtime }}
      runner: ${{ matrix.runner }}
      version: ${{ needs.version.outputs.version }}
      pack_id: MyApp
      main_exe: MyApp

  release:
    needs: appimage
    if: github.ref_type == 'tag'
    permissions:
      contents: write
    uses: aneillans/github-templates/.github/workflows/release-upload-assets.yml@v1
    with:
      tag: ${{ github.ref_name }}
      artifact_pattern: appimage-*
```

dotnet-windows takes the same inputs, minus `categories` and `tarball`, and
uploads `windows-<runtime>` holding `<pack_id>-<version>-<runtime>-Setup.exe`,
a matching `-Portable.zip`, and the Velopack update feed.

dotnet-macos takes the same inputs as dotnet-windows, plus `bundle_id` and
`entitlements`, and expects an `.icns` icon. It uploads `macos-<runtime>`
holding `<pack_id>-<version>-<runtime>-Setup.pkg`, a matching `-Portable.zip`,
and the Velopack update feed. The app is ad-hoc signed and not notarized, so
users clear quarantine (`xattr -dr com.apple.quarantine`) or allow it in
System Settings before the first launch.

Pass release-publish `required_assets` with a suffix per expected file, such as
`linux-x64.AppImage`, `win-x64-Setup.exe` or `osx-arm64-Setup.pkg`, because its default expects a
deploy zip. Callers still grant the permissions listed above: a template's job
can't start if it asks for more than its caller gives.

Keep one `build.yml` for all platforms, as release-cut dispatches a single
workflow. The release job then needs every platform's job, so a failure on one
leaves nothing half-attached. To attach several sets of artifacts, give
release-upload-assets one `artifact_pattern` per line.

The .NET templates take the SDK version from the repo root's `global.json`
when there is one, so `global_json_file` is only needed for one elsewhere.

### Android signing

dotnet-android signs only when `sign` is true. Sign on tags only, with the
secrets in an environment limited to tags, so branch and PR builds can't read
them. Required reviewers on that environment hold the dispatched build, and
release-cut's build-and-wait step, until someone approves.

```yaml
  android:
    needs: version
    uses: aneillans/github-templates/.github/workflows/dotnet-android.yml@v1
    with:
      project: src/MyApp.Android/MyApp.Android.csproj
      version: ${{ needs.version.outputs.version }}
      version_code: ${{ github.run_number }}
      package_name: MyApp
      sign: ${{ github.ref_type == 'tag' }}
      environment: ${{ github.ref_type == 'tag' && 'release' || '' }}
    secrets: inherit
```

The environment needs `ANDROID_KEYSTORE_BASE64`, `ANDROID_KEY_ALIAS`,
`ANDROID_STORE_PASSWORD` and `ANDROID_KEY_PASSWORD`. Renaming the calling
workflow file restarts `github.run_number`, and Play refuses a `versionCode` it
has already seen.

### iOS signing

dotnet-ios builds an unsigned IPA unless `sign` is true, which proves the app
compiles and AOTs without any secrets. The project must list `ios-arm64` in
`RuntimeIdentifier` or `RuntimeIdentifiers`: the template restores without a
runtime, so referenced projects' lock files stay RID-less. Signed builds use an Apple Distribution
certificate and an App Store provisioning profile; `testflight` then uploads
the IPA to App Store Connect. As with Android, sign on tags only, from an
environment limited to tags.

```yaml
  ios:
    needs: version
    uses: aneillans/github-templates/.github/workflows/dotnet-ios.yml@v1
    with:
      project: src/MyApp.iOS/MyApp.iOS.csproj
      version: ${{ needs.version.outputs.version }}
      build_number: ${{ github.run_number }}
      package_name: MyApp
      sign: ${{ github.ref_type == 'tag' }}
      testflight: ${{ github.ref_type == 'tag' }}
      environment: ${{ github.ref_type == 'tag' && 'release' || '' }}
    secrets: inherit
```

The environment needs `APPLE_DISTRIBUTION_P12` (base64 `.p12`),
`APPLE_DISTRIBUTION_P12_PASSWORD` and `IOS_PROVISIONING_PROFILE_BASE64`, and for
TestFlight an App Store Connect API key with the App Manager role:
`APPSTORE_ISSUER_ID`, `APPSTORE_KEY_ID` and `APPSTORE_PRIVATE_KEY` (the `.p8`
contents). `CFBundleShortVersionString` takes only the version's
major.minor.patch, so pre-release builds share their release's number and
differ by `build_number`. Each iOS workload release builds only with one Xcode
major.minor, so the template selects the one the workload names; the runner
image must have it. The default runner, `xcode-27`, suits the .NET 10 and 11
workloads that need Xcode 27; pass `runner: macos-26` for one that needs Xcode
26. `xcode_version` overrides the selection.

## Versioning

Callers pin to the moving major tag (`@v1`), not `@main`. Templates reference
their own composite actions at `@v1` too, so after tagging a release move `v1`
to it: `git tag -f v1 vX.Y.Z && git push -f origin v1`.
A bug fix here would otherwise change behaviour in every repo on the same
day with no changelog. 
While developing / iterating, `@main` or a branch head is fine since only you 
consume this repo.

## Secret handling

Templates take secrets in one of two ways. Use whichever the template offers,
and prefer the explicit form where both work.

### Explicit secrets

Templates with a fixed set of credentials declare them under
`workflow_call.secrets`. The caller passes each one by name:

```yaml
jobs:
  image:
    permissions:
      contents: read
      packages: write
    uses: aneillans/github-templates/.github/workflows/docker-build-push.yml@v1
    with:
      registry: ghcr.io
      registry_username: ${{ github.actor }}
      image_name: my-org/my-app
    secrets:
      registry_password: ${{ secrets.GITHUB_TOKEN }}
      # one id=value per line, read in the Dockerfile with RUN --mount=type=secret,id=...
      build_secrets: |
        licence_key=${{ secrets.LICENCE_KEY }}
```

| Template | Secrets |
|---|---|
| docker-build-push | `registry_password`, `build_secrets` |
| dotnet-nuget-publish | `feed_api_key` |
| cloudflare-worker-deploy | `cloudflare_api_token`, `cloudflare_account_id` |
| terraform-deploy | `tfvars_json`, `backend_hcl` |

The template only sees what is listed.

### Name-mapped secrets

Some templates need an open-ended set of secrets, so the caller names them in
an input and makes its secrets available to the template, which looks each
name up. How the caller does that depends on who owns the calling repo:

- Same owner as this repo (`aneillans/*`): `secrets: inherit`.
- Any other owner (e.g. `PostyFox/*`): GitHub only honours `secrets: inherit`
  within one org or enterprise, and silently passes nothing otherwise. Pass
  the `secrets_json` secret instead:

  ```yaml
      secrets:
        secrets_json: ${{ toJSON(secrets) }}
  ```

| Template | Input | Format, one per line | Becomes |
|---|---|---|---|
| dotnet-ci | `env_secrets` | `ENV_NAME=SECRET_NAME` or `SECRET_NAME` | env var for restore/build/test |
| terraform-deploy | `env_secrets` | `ENV_NAME=SECRET_NAME` or `SECRET_NAME` | env var, e.g. `TF_VAR_x`, `CLOUDFLARE_API_TOKEN` |
| helm-deploy | `secret_values` | `helm.path=SECRET_NAME` | chart value, via a temporary values file |
| helm-deploy | `var_values` | `helm.path=VAR_NAME` | chart value from a configuration variable |
| helm-deploy | `kubeconfig_secret` | `SECRET_NAME` (default `KUBE_CONFIG`) | base64-decoded kubeconfig |

```yaml
jobs:
  ci:
    permissions:
      contents: read
      checks: write
      pull-requests: write
    uses: aneillans/github-templates/.github/workflows/dotnet-ci.yml@v1
    with:
      project: MySolution.slnx
      env_secrets: |
        LICENSE_KEY
        NUGET_TOKEN=PRIVATE_FEED_TOKEN
    secrets: inherit

  deploy:
    uses: aneillans/github-templates/.github/workflows/helm-deploy.yml@v1
    with:
      environment: production
      chart: deploy/helm/my-app
      release: my-app
      namespace: my-app
      secret_values: |
        postgres.password=DB_PASSWORD
        oauth.clientSecret=OIDC_CLIENT_SECRET
      var_values: |
        config.smtp.host=SMTP_HOST
    secrets: inherit
```

- Names are case-insensitive, as in GitHub. Whitespace in a line is stripped.
- A name that can't be found fails the job; it is never exported or rendered
  as empty. Leave optional secrets out of the mapping.
- Both forms hand the template every repo and org secret the caller can see,
  not just the mapped ones.

### Environment secrets

A job that calls a reusable workflow can't set `environment:`, so the caller
can't read environment-scoped secrets and pass them on. Templates with an
`environment` input (terraform-deploy, cloudflare-worker-deploy, helm-deploy)
run their job under that environment, so its approvals, deployment branch
policies and variables apply.

From another owner (e.g. `PostyFox/*`), environment secrets don't reach the
template job: its `secrets` context held only `github_token` in a real
helm-deploy run, while the environment's variables arrived. Use a composite
action in a job of your own instead, where `secrets` includes them:

```yaml
  production:
    runs-on: self-hosted
    environment: production
    steps:
      - uses: aneillans/github-templates/actions/helm-deploy@v1
        with:
          chart: deploy/helm/my-app
          release: my-app
          namespace: my-app
          secret_values: |
            postgres.password=DB_PASSWORD
          var_values: |
            config.host=APP_HOST
          secrets_json: ${{ toJSON(secrets) }}
          vars_json: ${{ toJSON(vars) }}
```

Values in `vars_json` appear in the job log, so keep anything sensitive in
secrets.

Explicit secrets must be repo or org secrets, because the caller resolves them
outside the environment.

dotnet-ci, node-ci and docker-build-push have no `environment` input and can
only use repo and org secrets.

### Other notes

- Never put a secret in `with:` or in docker-build-push's `build_args`. Inputs
  aren't treated as secrets, and build args stay in the image history. Use
  `build_secrets` for anything the Dockerfile needs at build time.
- Values from the `secrets` context are masked in logs, and `env_secrets` also
  masks each line of a multi-line value.
- Keep deploy credentials in environments with branch policies rather than
  repo secrets, so PR runs can't read them; this is just good GitHub hygiene.