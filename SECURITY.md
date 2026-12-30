# Security policy

## Supported versions

Orvano is in **public beta**, before its first stable release. Security fixes land on `main` and ship in the next prerelease tag; older prereleases get no backports. Run the newest prerelease, and upgrade when a new one is out.

| Version | Supported |
| --- | --- |
| `main` | yes |
| the newest prerelease | yes |
| any older prerelease | no |

## What Orvano defends

The [threat model](docs/security/threat-model.md) names every trust boundary (B1 to B20), its threats, its controls and the tests that prove them. The [security page](https://orvano.dev/docs/operate/security/) in the docs says the same in plain words, and lists what stays your job when you run Orvano. The project reviewed itself against the model before the public beta ([spec 0097](docs/specs/0097-security-review-threat-model/index.md)). Nobody outside the project has tested Orvano yet.

## Reporting a vulnerability

Please report vulnerabilities **privately**, through GitHub's private vulnerability reporting:

1. Go to the [Security tab](https://github.com/orvanohq/orvano/security) of this repository.
2. Choose **Report a vulnerability** (or open [a new advisory](https://github.com/orvanohq/orvano/security/advisories/new) directly).

Please don't open a public issue, pull request or discussion about it.

A helpful report includes:

- what is affected (a module, endpoint, the CLI, the Compose setup) and the commit you tested
- steps to reproduce, or a small proof of concept
- what an attacker could do with it, as you see it

## What happens next

We will acknowledge your report, keep you updated while we investigate, and agree a disclosure date with you once a fix is ready. We will credit you in the advisory unless you would rather stay anonymous.

## In scope

Anything that crosses a boundary of the threat model: one project reaching another's data, a member, key, user or agent going past its role or scopes, code escaping the function sandbox, a request reaching the host's private network, a secret or credential leaking into an answer, a log or telemetry, and a release that is not what it claims to be. That covers the `orvano` server and `orvano-executor`, the console, the CLI, the SDKs, the Compose stack, `install.sh` and the release workflow.

## Out of scope

- Deployments you don't own or have permission to test
- Denial of service through sheer traffic volume
- What the threat model lists as the operator's job (its *Operator duties*), such as a leaked master key or a server left unpatched
- What an instance `admin` can do inside a project: admins are trusted in every project of their instance
- Problems in third party dependencies that are already public (please report those upstream)
