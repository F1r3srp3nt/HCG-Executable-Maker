# HCG Signing Studio

HCG Signing Studio is a separate desktop app for signing, packaging, verifying and handing off apps that are already
built. It has **no signing engine of its own**. Every operation runs in HCG Executable Maker's engine: the same Sign an
existing app pipeline, Developer ID diagnosis, notary check, Signing Doctor, Release Passports and Store submission
manifest that Maker's own pages use. Studio talks to it through a versioned local interface, **hcg-signing/1**.

```
HCG Signing Studio (src/HCG.SigningStudio, …Core)  ──hcg-signing/1──▶  HCG Executable Maker --signing-api
        (choices, display, checks of results)                          (SigningApiService → ExistingAppDistribution,
                                                                         DeveloperIdDiagnostics, NotaryProfileCheck,
                                                                         MacSigningDoctor, ReleasePassport, StoreSubmission)
Shared data shapes only: src/HCG.Signing.Contract
```

## What works now

| | Status |
|---|---|
| macOS: already-built `.app`, or a ZIP holding one | **Supported** (Maker's Sign an existing app) |
| Windows (Authenticode) | Not offered. Maker has `--authenticode-sign`, but it is not exposed through hcg-signing/1 yet. |
| iOS re-signing | Not offered (HCG Impactor's). |
| Linux | No signing adapter exists. |

Capabilities report each platform truthfully. Studio offers only what Maker reports as `supported` on this computer.

Studio provides:

- **Import and inspection**: bundle ID, version, architectures, minimum macOS, Mach-O files, whether it is a .NET app, and
  the current signature.
- **Certificates and private keys**: the read-only Developer ID diagnosis. It tells apart absent, private key missing,
  expired, untrusted, keychain unreadable, and keychains outside the search list. The notary profile is checked with Apple.
- **Product, owner and publisher**: see the rules below.
- **Entitlement review and a signing preview**: Maker's plan, with its problems, warnings, signer, entitlements and outputs.
- **Signing, packaging and verification**: ZIP, plus optionally .pkg and .dmg. Notarization runs only when explicitly
  requested; the profile is checked first.
- **Results**: SHA-256 of each file, Release Passports, source commit, signing reports, and the platform signer (certificate
  subject, team, SHA-1 and SHA-256 fingerprints).
- **Ship to Store**: Maker's own `--ship-to-store --manifest`, the same integration as Maker. It creates a private draft and
  returns a receipt with the Store Control Center link. It never publishes.

## Choosing Executable Maker

Studio looks, in order, at:

1. the Maker you chose earlier (Choose Maker…);
2. `HCG_EXECUTABLE_MAKER`;
3. `/Applications` and `~/Applications` (`HCG Executable Maker.app/Contents/MacOS/HCGExecutableMaker`);
4. local builds from `tools/build-local-mac.sh` (`~/HCG-Executable-Maker-builds/…`).

It starts each candidate with `--signing-api capabilities` and uses it only if all of these hold:

- the protocol is `hcg-signing/1`;
- the version is Maker 0.4.0 or later;
- macOS signing is `supported` on this Mac.

When a candidate is rejected, Studio says why: not found, cannot be started, writable by other users (never started), no
signing interface (an older Maker), wrong protocol, or too old.

## The interface (hcg-signing/1)

```
HCGExecutableMaker --signing-api capabilities                                  # one JSON object
HCGExecutableMaker --signing-api run --request <request.json> --stdin-control  # JSON Lines events
```

- **No shell, no request data on the command line.** Studio starts Maker directly with these fixed arguments. The request
  is a JSON file in Studio's own folder, readable by this user only. Maker reads it strictly: unknown members are refused,
  paths must be absolute, and SHA-1s and profile names are validated. Maker then passes values to its tools as argument
  lists.
- **Operations**: `inspect`, `diagnose`, `products`, `preview`, `sign`, `store-handoff`.
- **Events**: `log`, `step` (name, passed/failed/warning), `result` (the operation's JSON) and `error` (code, text).
  Standard output carries only the protocol; anything else goes to standard error.
- **Cancellation**: `cancel` on standard input, or standard input closing, cancels the run. Studio stops Maker if it has
  not ended 15 s later. The input is never changed; files made before the cancellation stay in the output folder.
- **Exit codes**: 0 done, 1 failed (an event says why), 2 invalid request, 130 cancelled.
- **Versioning**: additive changes raise the minor version (`protocolMinor`). Anything a 1.x client could misread raises the
  major version.

## Owner, publisher and the certificate

- **Publishing permission** comes from HCG Store: `GET /api/v1/publishing/products` lists the products Maker's HCG session
  may publish, and HCG decides it.
- **Owner and publisher** are recorded only where HCG's registry states them. Today HCG Store's registry states a central
  ID and registry status, but **no owner or publisher**, so none is recorded. "Hakmi Capital Group" appears as owner or
  publisher only when the registry says so. A product ID typed into Studio is marked *not verified*, with no owner or
  publisher.
- **The platform signer** is recorded separately: the certificate subject, team and fingerprints as macOS reads them from
  the signature and the keychain.
- **A publisher label never changes the certificate's legal identity**, and every report says so.
- **Platform signing keys** stay in the macOS keychain. Studio and Maker never export or read them. `codesign` uses them by
  SHA-1.

## Store handoff

`store-handoff` writes, next to the signed files:

- `store-submission.json`: Maker's Store manifest. It asks for a **private** draft and has `"publishes": false`.
- `signing-handoff.json`: hashes, passports, both signing reports, the platform signer and the product claim.

Only files of that sign run, unchanged since, are accepted. Developer ID files must be notarized, stapled and accepted by
Gatekeeper.

**TEST signatures** (ad-hoc, no certificate, never notarized):

- They are labelled everywhere: file names, reports, the draft's first release note, and `"testSignature": true`.
- They are never ready for distribution.
- Maker's Ship to Store accepts a TEST manifest only on a **TEST Store on this computer**. It refuses a real HCG Store with
  exit 8, before signing in or contacting it.

`--ship-to-store --json-receipt <file>` writes the receipt: release ID, status, requested eligibility, artifacts,
`publishes: false` and the Control Center link. Approval and publication remain people's decisions in HCG Store.

## Proven so far

- **Unit tests (Linux)**:
  - request validation, capabilities and compatibility judgment;
  - owner/publisher claims;
  - the handoff rules: TEST label, private draft, changed or foreign files, not-ready Developer ID files;
  - ZIP inspection staying inside its staging folder;
  - a stand-in Maker proves hostile request paths never reach a command line, and that cancellation reaches Maker.
- **macOS CI** (`macos-sign-existing`), with the real Maker and Studio on a hosted Mac:
  - Studio's headless vertical slice: import a real .NET app → Maker inspects → preview → TEST-signed copy, verified
    independently with `codesign` → Release Passports matching the bytes → private, TEST-labelled Store handoff;
  - Maker refuses that handoff for a real Store;
  - an older Maker is explained and not used;
  - the window starts.
- **Not proven in CI**: Developer ID signing, notarization and an upload to a Store. They need real certificates, a notary
  profile and a signed-in HCG session on your Mac.

## Build and run

```
git pull
dotnet build src/HCG.ExecutableMaker.App -c Release
dotnet build src/HCG.SigningStudio -c Release
src/HCG.SigningStudio/bin/Release/net10.0/HCGSigningStudio --version
src/HCG.SigningStudio/bin/Release/net10.0/HCGSigningStudio            # the window; Choose Maker… if it is not found
```

Point Studio at the Maker you just built (`src/HCG.ExecutableMaker.App/bin/Release/net10.0/HCGExecutableMaker`), or at a
`tools/build-local-mac.sh` build. The same slice CI runs:

```
HCGSigningStudio --headless-slice --maker <HCGExecutableMaker> --app <X.app> --entitlements <plist> --out <dir> --release-version <app version> --build-number <n>
```

## A future HCG release attestation (design note, not implemented)

An HCG signature over a release ("HCG attests these bytes, this product, this source commit") would be a **separate layer**
from Apple or Windows platform signing:

- **Separate keys**: never the Developer ID or Authenticode key, and never stored by Studio or Maker. It would be an HCG
  release-attestation key in HSM- or KMS-backed custody, with a reviewed key-management design covering:
  - who may sign;
  - two-person approval for production;
  - rotation and revocation;
  - an audit log;
  - a published verification key.
- **Separate object**: a detached attestation (for example an in-toto/DSSE statement) over the Release Passport's artifact
  SHA-256, product ID and source commit. It is stored next to, never inside, the platform signature.
- **Separate trust**: Gatekeeper and SmartScreen keep judging the platform signature. HCG Store and HCG Repo would verify
  the HCG attestation.
- **Before any implementation**: the key-management design needs founder review, and the central services (HCG ERP/Store)
  need to adopt a verification contract. Nothing in this foundation creates, stores or uses such a key.
