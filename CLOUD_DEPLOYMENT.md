# Cloud deployment guide: Security Policy Intelligence on one Linux server

## Contents
- [0. Before you start](#0-before-you-start)
- [1. What the project needs to run](#1-what-the-project-needs-to-run)
- [2. Target architecture](#2-target-architecture)
- [3. Files, images and publishing](#3-files-images-and-publishing)
- [4. Deployment steps](#4-deployment-steps)
- [5. Feature tests](#5-feature-tests)
- [6. Operations](#6-operations)
- [7. Findings, assumptions and open questions](#7-findings-assumptions-and-open-questions)
- [8. Launch checklist](#8-launch-checklist)
- [Sources](#sources)

This guide hosts the current repository on **one Linux cloud server**:
- **Docker Compose** runs everything.
- **Cloudflare** provides DNS and the public edge.
- The existing PostgreSQL and Ollama Compose services are reused, and the Web app and API are containerised next to them.

Domain: **`spipolicy.site`**. The server pulls versioned images from **GitHub Container Registry** (`ghcr.io/vkc5/spi-api`,
`spi-web`, `spi-migrate`) and never builds from source. The deployment files are in the repository (section 3.1),
based on commit `9135854`. Their build and a full local smoke test passed on 2026-12-28 (section 7). The short
first-deploy checklist is at the start of section 4.

Labels used below:
- **[Confirmed]**: verified in the repository (with the file path) or by the local smoke test.
- **[Assumption]**: cannot be verified from the repository; the guide gives a test for it.
- **[Required]**: needed before launch. **[Optional]**: can wait.

---

## 0. Before you start

> **Approval and data [Required].** In the cloud, documents, chunks and embeddings live on a provider's server.
> Cloudflare also sees every page and response, because it terminates TLS at its edge. The project rules say
> development and tests never send real company documents anywhere (`CLAUDE.md`, "Phase 4 rules"). **Get written
> owner approval before loading real VirtuThinko documents**, and start a data-protection review under Bahrain's
> PDPL that also covers Cloudflare. Until then, test only with fictional and public NIST documents. The system is
> not production-ready (`CLAUDE.md`, "Known production limitations"): treat this as a hosted pilot.

You need:
- A Linux cloud server with an NVIDIA GPU for Local AI (section 2.3).
- A domain whose DNS you can move to Cloudflare.
- A Cloudflare account (the Free plan is enough).
- SSH access to the server.

On your PC you only need an SSH client and a browser. Everything is built on the server.

---

## 1. What the project needs to run

### 1.1 Components [Confirmed]

| Component | Role | Evidence |
|---|---|---|
| Web (MVC) | The only public app. Talks to the API over **HTTPS** (`Api:BaseUrl` must be `https://`). Cookie sessions live in an in-memory ticket store. | `src/SecurityPolicy.Web/Program.cs`, `src/SecurityPolicy.Web/ApiClients/ApiOptions.cs` |
| API | REST API **plus all background workers**: processing, embedding, evaluation, retention, email. | `src/SecurityPolicy.Api/Program.cs`, `src/SecurityPolicy.Infrastructure/DependencyInjection.cs` (lines 75, 168–177) |
| OCR worker | Child process started by the API per scanned document (PDFium + Tesseract). Copied to `ocr-worker/` on publish. | `src/SecurityPolicy.Api/SecurityPolicy.Api.csproj` (lines 22–40), `src/SecurityPolicy.Infrastructure/Processing/LocalOcrEngine.cs` |
| PostgreSQL 17 + pgvector + pg_trgm | Existing Compose service `postgres` (`pgvector/pgvector:pg17-trixie`), volume `postgres_data`. Migrations are **never applied at startup**. | `docker-compose.yml`, `src/SecurityPolicy.Infrastructure/Persistence/ApplicationDbContext.cs` (lines 68–69) |
| Ollama | Existing Compose service `ollama` (`ollama/ollama:0.40.19`, profile `ai`, `OLLAMA_NO_CLOUD=1`), volume `ollama_models`. GPU through `docker-compose.gpu.yml`. | `docker-compose.yml`, `docker-compose.gpu.yml` |
| Gmail SMTP (optional) | Invitations and password resets, port 587 STARTTLS | `src/SecurityPolicy.Infrastructure/Email/SmtpEmail.cs`, `scripts/Configure-Gmail.ps1` |
| DeepSeek (optional) | Hybrid answer generation only, with owner approval; key via `Ai__DeepSeek__ApiKey` | `src/SecurityPolicy.Application/Ai/AiOptions.cs` (line 46) |
| Not deployed | Malware scanning (`MalwareScanning:Enabled=false`). **Never claim uploads are scanned.** | `src/SecurityPolicy.Api/appsettings.json` |

### 1.2 Versions and startup checks [Confirmed]

**Versions and commands**
- .NET SDK 9.0.312 (`global.json`, `rollForward: latestPatch`) and `net9.0`. .NET 9 is out of support, and the
  owner deferred the upgrade.
- `dotnet-ef` 9.0.14 (`.config/dotnet-tools.json`).
- Start commands: `dotnet SecurityPolicy.Api.dll` and `dotnet SecurityPolicy.Web.dll`.
- Operator commands: `SecurityPolicy.Api bootstrap-admin --email … --password-stdin` and
  `SecurityPolicy.Api check-config`. `check-config` never prints values.
- Health checks: API only, `/health/live` and `/health/ready`. The Web app has no health endpoint.

**Startup checks**

The API stops at startup when:
- `ConnectionStrings:Database` is missing or incomplete (`DependencyInjection.cs`, lines 28–46);
- `App:PublicBaseUrl` is not an `https://` origin (`src/SecurityPolicy.Application/Common/Options.cs`, line 20);
- **`Ai:Ollama:BaseUrl` is not loopback** (`AiOptions.cs`, line 332). "Loopback" means `Uri.IsLoopback` or the host
  `localhost` (`AiOptions.cs`, line 386), unless `Ai:Ollama:AllowNonLoopbackEndpoint=true`.

The Web app stops at startup when `Api:BaseUrl` is not `https://`.

**Defaults that break in containers**
- `AllowedHosts=localhost;127.0.0.1` in both apps.
- Documents, Data Protection keys and tessdata default to `~/.local/share/SecurityPolicyIntelligence/…`
  (`InfrastructureServices.cs`, line 36; key paths in both `Program.cs` files).
- On Linux, the keys are stored unencrypted, because DPAPI is Windows-only.
- **The API key folder protects users' MFA authenticator keys**: losing it breaks MFA and emailed links.

**Client IP path**
- The Web app sends **its own view of the client IP** to the API as `X-Forwarded-For`
  (`src/SecurityPolicy.Web/ApiClients/ApiPlumbing.cs`, lines 70–75).
- The API trusts that header only from `ForwardedHeaders:KnownProxies` (default loopback;
  `src/SecurityPolicy.Api/Program.cs`, lines 99–109).
- The Web app itself has **no** forwarded-headers handling.

---

## 2. Target architecture

### 2.1 Overview

```
Browser ──HTTPS──► Cloudflare edge (DNS proxied, SSL "Full (strict)")
                        │  HTTPS, Cloudflare Origin CA certificate; only Cloudflare IP ranges allowed in
                        ▼
  ┌───────────────────────── one Linux server, Docker Compose project "securitypolicy" ─────────────────────┐
  │ network "edge" 172.30.1.0/24                     network "backend" 172.30.0.0/24                        │
  │                                                                                                         │
  │  caddy 172.30.1.10 :443 ──HTTPS (internal CA)──► web 172.30.1.20 / 172.30.0.20 :7001                    │
  │                                                     │ HTTPS https://api:7002 (internal CA)              │
  │                                                     ▼                                                   │
  │                                   ┌── shared network namespace (alias "api") ──┐                       │
  │                                   │ ollama  listens 127.0.0.1:11434 (GPU)      │──► postgres :5432      │
  │                                   │ api     listens 0.0.0.0:7002               │    (backend only)      │
  │                                   │   calls http://127.0.0.1:11434 (loopback)  │──► Gmail / DeepSeek    │
  │                                   └────────────────────────────────────────────┘    (outbound only)    │
  └─────────────────────────────────────────────────────────────────────────────────────────────────────────┘
```

- Only Caddy publishes a host port (443).
- PostgreSQL and Ollama publish nothing. Their base-file ports are removed with `!reset []`.
- Caddy is not on the backend network, so it cannot reach the API, the database or Ollama.

### 2.2 How the loopback-only Ollama rule is kept [Confirmed rule, Assumption for Docker behaviour]

A normal Compose URL such as `http://ollama:11434` is **rejected** by the API at startup (`AiOptions.cs`, line 332).
The proposed Compose file keeps the rule unchanged in three ways:
1. The `api` service uses `network_mode: "service:ollama"`. The API container shares Ollama's network namespace,
   so `127.0.0.1` inside the API **is** Ollama's loopback. `Ai:Ollama:BaseUrl` stays at the default
   `http://127.0.0.1:11434`, and `AllowNonLoopbackEndpoint` stays `false`.
2. Ollama is told to listen on `OLLAMA_HOST=127.0.0.1:11434`. Inside the shared namespace, only processes in
   that namespace (the API and Ollama itself) can connect. The Web app, Caddy and PostgreSQL cannot.
3. Ollama publishes no host port (`ports: !reset []`).

**Trade-offs of this design**
- Compose does not allow `networks:` on a service that uses `network_mode: service:…` ([Compose services reference](https://docs.docker.com/reference/compose-file/services/)).
  That is why the network alias `api` is set on the `ollama` service. The Web app reaches the API at
  `https://api:7002`.
- **Restarts [Confirmed in the local smoke test].** The API's `depends_on` uses `restart: true`, so
  `docker compose restart ollama` restarts the API too, and the API reaches Ollama again. A full
  `docker compose stop` / `up -d` also recovered.
- **Boot [Assumption].** At boot, `deploy/cloud/spi-compose.service` runs `docker compose up -d`, so the start order
  doesn't depend on Docker's own restart policy. Test T7 (d) checks a real reboot.

Test T0 (section 5) proves the rule from every container.

**Rejected alternative:** `Ai__Ollama__AllowNonLoopbackEndpoint=true` with `http://ollama:11434` on an internal
network. It is simpler, but it relaxes a project rule ("Ollama stays loopback-only", `CLAUDE.md`). Use it only with
the owner's written approval.

### 2.3 Server size

| Option | Use | Notes |
|---|---|---|
| **GPU server (recommended)** | Local AI answers (Gemma 4 E4B) and BGE-M3 embeddings | NVIDIA GPU with ≥ 12 GB VRAM (measured peak 9.6 GB on an RTX 5070, `docs/development/phase-4-retrieval-evaluation.md`), ≥ 16 GiB RAM, 4+ vCPU, 100 GiB persistent SSD, x86_64, Ubuntu 24.04. For example AWS `g4dn.xlarge` (NVIDIA T4 16 GB) in Middle East (Bahrain); new AWS accounts usually need a G-instance vCPU quota increase first ([AWS re:Post](https://repost.aws/knowledge-center/ec2-on-demand-instance-vcpu-increase)). |
| CPU-only server (lower cost) | Hybrid mode with DeepSeek only | Omit `docker-compose.gpu.yml`. Embeddings run on the CPU (slow indexing). Local answers become impractically slow. Hybrid needs owner approval and costs money per answer. |

**Disk:** use a disk that survives stop and start (for example EBS or a provider block volume). Never use an
ephemeral instance store for `/var/lib/docker` or `/srv/spi-backups`.

**Speed [Assumption]:** answer speed on another GPU differs from the development measurements, so re-measure it in
test T5.

---

## 3. Files, images and publishing

### 3.1 Files in the repository

| File | Status | Purpose |
|---|---|---|
| `src/SecurityPolicy.Api/Dockerfile` | **Added** | Two targets: `runtime` (API + OCR worker + Tesseract + checksum-verified tessdata) and `migrator` (EF Core migration bundle) |
| `src/SecurityPolicy.Web/Dockerfile` | **Added** | Web image |
| `.dockerignore` | **Added** | Keeps `.env*`, `secrets.json`, `appsettings.Local.json`, keys, certificates, `bin/`, `obj/`, `.git`, docs and tests out of every build |
| `docker-compose.cloud.yml` | **Added** | Overlay on `docker-compose.yml` (+ `docker-compose.gpu.yml`). It references the **published images**, so the server never builds. |
| `deploy/caddy/Caddyfile` | **Added** | `spipolicy.site` (and `www.` → redirect), Cloudflare Origin CA certificate, `CF-Connecting-IP`, reverse proxy to Web |
| `deploy/caddy/update-cloudflare-ips.sh` | **Added** | Generates `deploy/caddy/cloudflare-trusted.caddy` (git-ignored) |
| `deploy/cloud/server.env.example`, `api.env.example`, `web.env.example` | **Added** | Placeholder templates; the real files live only on the server |
| `deploy/cloud/spi-compose.service` | **Added** | Starts the stack at boot in dependency order |
| `deploy/backup/spi-backup.sh`, `.service`, `.timer` | **Added** | Nightly encrypted backup |
| `scripts/Publish-Images.ps1` | **Added** | Builds and pushes the three images with one version tag |
| `.gitignore` | **Changed** | Adds `deploy/caddy/cloudflare-trusted.caddy` |
| `src/SecurityPolicy.Web/Program.cs` | **Change still needed** (section 3.3) | Real client IPs in audit logs and rate limits |
| `docker-compose.yml`, `docker-compose.gpu.yml`, all API code | Unchanged | Reused |

The owner reviews and commits these files; nothing is staged.

### 3.2 Images on GitHub Container Registry [Confirmed by a local build and smoke test, 2026-12-28]

| Image | Built from | Contents |
|---|---|---|
| `ghcr.io/vkc5/spi-api:<tag>` | `src/SecurityPolicy.Api/Dockerfile`, target `runtime` | Ubuntu 24.04 ASP.NET 9 runtime, API, OCR worker, `libtesseract5`/`liblept5`, `eng`/`ara` tessdata in `/opt/tessdata`; runs as non-root `app` (UID 1654) |
| `ghcr.io/vkc5/spi-migrate:<tag>` | same file, target `migrator` | Self-contained EF Core bundle `/efbundle` with all 8 migrations |
| `ghcr.io/vkc5/spi-web:<tag>` | `src/SecurityPolicy.Web/Dockerfile` | Web app; non-root |

**Tag:** `<yyyy.MM.dd>-<short commit>`, for example `2026.12.29-a1b2c3d`. All three images share one tag, set as
`SPI_TAG` in the server's `.env`. Do not deploy `latest`.

**No credentials in the images [Confirmed].** The 2026-12-28 build was scanned:
- no `secrets.json`, `.env`, `*.pfx`, `*.key` or `appsettings.Local.json`;
- `appsettings.json` contains only empty secret fields (`"ApiKey": ""`);
- User Secrets live in `%APPDATA%`, outside the build context.

All real settings come from `/etc/spi/*.env` and Compose secrets at run time.

**OCR on Linux [Confirmed].** The TesseractOCR package's Linux loader looks for `x64/libleptonica-1.85.0.dll.so` and
`x64/libtesseract55.dll.so` next to the worker, and needs `libdl.so`. The Dockerfile links Ubuntu's
libraries under those names. With that, the worker inside the image read a fictional scanned page at 95%
confidence.

**Publish (owner, on a PC with Docker):**
1. Commit the files from 3.1. The script refuses to run while tracked files have uncommitted changes, so the tag
   always matches a commit.
2. Create a GitHub **classic personal access token** with `write:packages` (Settings → Developer settings →
   Personal access tokens → Tokens (classic)). GHCR authenticates with classic tokens
   ([GitHub: working with the Container registry](https://docs.github.com/en/packages/working-with-a-github-packages-registry/working-with-the-container-registry)).
3. Sign in. Paste the token at the prompt; never put it in a file or a command line:
   ```powershell
   docker login ghcr.io -u <GITHUB_USERNAME>
   ```
4. Build and push:
   ```powershell
   powershell -File scripts\Publish-Images.ps1               # prints the tag at the end
   ```
5. On GitHub → your profile or the `vkc5` organization → **Packages**: the three packages are **private** by default.
   Keep them private. The `org.opencontainers.image.source` label links them to the repository.

**Deployer access:**
- Give the deployer read access: Package settings → Manage access, or repository access through the source link.
- The deployer then creates their own classic token with only `read:packages`.
- Don't share your write token.

### 3.3 `src/SecurityPolicy.Web/Program.cs` (change) [Required for real client IPs]
**Confirmed by the smoke test:**
- Caddy resolved the test client address correctly (`client_ip 203.0.113.7`).
- But the audit log recorded `auth.login.succeeded` from `172.30.1.10`, Caddy's address. The Web app passes its own
  view of the client to the API (`ApiPlumbing.cs`, lines 70–75).
- Until this change is in the image, all users share one per-IP login limit (10/min, API) and one form limit
  (20/min, Web), and audit logs show Caddy instead of the visitor.

**The change.** Add at the top:
```csharp
using System.Net;
using Microsoft.AspNetCore.HttpOverrides;
```
After `builder.Services.AddHttpContextAccessor();` add (this mirrors the API, `src/SecurityPolicy.Api/Program.cs`,
lines 99–109):
```csharp
// Behind a reverse proxy: trust X-Forwarded-For / -Proto only from the configured proxy addresses.
builder.Services.Configure<ForwardedHeadersOptions>(options =>
{
    options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
    options.ForwardLimit = 1;
    options.KnownProxies.Clear();
    options.KnownNetworks.Clear();
    foreach (string proxy in builder.Configuration.GetSection("ForwardedHeaders:KnownProxies").Get<string[]>() ?? ["127.0.0.1", "::1"])
    {
        options.KnownProxies.Add(IPAddress.Parse(proxy));
    }
});
```
Directly after `var app = builder.Build();` add:
```csharp
app.UseForwardedHeaders();
```

**Tests to add** (`tests/SecurityPolicy.IntegrationTests`, Web factory):
- `X-Forwarded-For` from a configured proxy sets `RemoteIpAddress`.
- The header is ignored from an unlisted address.

Since ASP.NET Core 9.0.6, headers from proxies that are not explicitly trusted are ignored, so the explicit list is
needed ([breaking change](https://learn.microsoft.com/en-us/aspnet/core/breaking-changes/8/forwarded-headers-unknown-proxies),
[proxies and load balancers](https://learn.microsoft.com/en-us/aspnet/core/host-and-deploy/proxy-load-balancer)).

**Do not** use `ASPNETCORE_FORWARDEDHEADERS_ENABLED` instead: it trusts any upstream.

---

## 4. Deployment steps

Where each command runs is marked: **[Owner PC]**, **[Cloudflare]**, **[Provider console]**, **[Server]** (SSH as a
sudo user) or **[Browser]**. Replace every `<PLACEHOLDER>`. Never put real secrets in the repository, this file,
chat or tickets.

### First-deploy checklist (short version)
1. **Registry:** owner publishes the images (3.2) and gives the deployer read access. On the server:
   `docker login ghcr.io -u <DEPLOYER_GITHUB_USERNAME>`, then paste a `read:packages` token.
2. **Certificates:**
   - Cloudflare Origin CA certificate for `spipolicy.site` and `*.spipolicy.site` → `/etc/spi/secrets/cf-origin.*`;
   - internal CA and certificate (names `web`, `api`, `localhost`) → `/etc/spi/secrets/spi-internal*`.
3. **Secrets:** `/opt/spi/.env`, `/etc/spi/api.env`, `/etc/spi/web.env` from the templates, all `chmod 600`.
4. **Pull:** `docker compose pull`.
5. **Models:** `docker compose up -d postgres ollama`, then `ollama pull bge-m3` and `ollama pull gemma4:e4b-it-qat`.
6. **Migrations:** `docker compose run --rm migrate`; expect 8 migrations.
7. **Start:** `docker compose up -d`. Then bootstrap the administrator and run tests T0–T7.

The detailed steps follow.

### Step 1: Publish the images [Owner PC]
Follow section 3.2 and note the tag that the script prints. Then make the deployment bundle. It contains only the
Compose files and `deploy/`, no source code and no secrets:
```powershell
git -c core.autocrlf=false archive --format=tar.gz -o spi-deploy.tar.gz HEAD docker-compose.yml docker-compose.gpu.yml docker-compose.cloud.yml deploy
```
`core.autocrlf=false` keeps Linux line endings in the shell scripts. Send `spi-deploy.tar.gz` and the tag to the
deployer. It holds no secrets, so any channel is fine.

### Step 2: Server and firewall [Provider console]
1. Create the server (section 2.3): Ubuntu 24.04 x86_64, persistent SSD, static public IP.
2. In the **provider firewall**:
   - allow TCP 443 **only from Cloudflare's ranges** (<https://www.cloudflare.com/ips-v4>,
     <https://www.cloudflare.com/ips-v6>);
   - allow TCP 22 only from the admin IP;
   - deny everything else inbound.
3. Do not rely on `ufw`: Docker-published ports bypass it
   ([Docker docs](https://docs.docker.com/engine/network/packet-filtering-firewalls/); alternative in 6.5).

### Step 3: Cloudflare DNS and TLS for `spipolicy.site` [Cloudflare]
1. Add `spipolicy.site` to Cloudflare and set the two Cloudflare nameservers at the registrar. Wait for **Active**.
2. **DNS → Records:**
   - `A` record, name `@`, IPv4 `<SERVER_IP>`, **Proxied** (orange cloud);
   - `CNAME` record, name `www`, target `spipolicy.site`, **Proxied**.
3. **SSL/TLS → Overview:** **Full (strict)**.
4. **SSL/TLS → Origin Server → Create certificate:** RSA 2048, hostnames `spipolicy.site` and `*.spipolicy.site`,
   15 years. Keep the certificate and private key open for step 6; the key is shown only once.
5. **SSL/TLS → Edge Certificates:** Always Use HTTPS **on**; Minimum TLS **1.2**.
6. **Turn off:** Rocket Loader, Email Address Obfuscation and Pseudo IPv4, and do not create a "Cache Everything"
   rule. The CSP blocks injected scripts, and Pseudo IPv4 would replace `CF-Connecting-IP`.
7. **Timeout:** Cloudflare returns 524 after about 125 s without a response
   ([Error 524](https://developers.cloudflare.com/support/troubleshooting/http-status-codes/cloudflare-5xx-errors/error-524/)).
   Normal answers take seconds; a long GPU queue can hit this.

### Step 4: Install Docker and the GPU runtime [Server]
```bash
sudo apt-get update && sudo apt-get install -y ca-certificates curl gnupg openssl
sudo install -m 0755 -d /etc/apt/keyrings
sudo curl -fsSL https://download.docker.com/linux/ubuntu/gpg -o /etc/apt/keyrings/docker.asc
echo "deb [arch=$(dpkg --print-architecture) signed-by=/etc/apt/keyrings/docker.asc] https://download.docker.com/linux/ubuntu $(. /etc/os-release && echo "$VERSION_CODENAME") stable" \
  | sudo tee /etc/apt/sources.list.d/docker.list >/dev/null
sudo apt-get update && sudo apt-get install -y docker-ce docker-ce-cli containerd.io docker-buildx-plugin docker-compose-plugin
sudo usermod -aG docker $USER && newgrp docker
docker compose version                       # v2.24 or later (needed for !reset)

# GPU server only
nvidia-smi                                   # if missing: sudo ubuntu-drivers install && sudo reboot
curl -fsSL https://nvidia.github.io/libnvidia-container/gpgkey | sudo gpg --dearmor -o /usr/share/keyrings/nvidia-container-toolkit-keyring.gpg
curl -fsSL https://nvidia.github.io/libnvidia-container/stable/deb/nvidia-container-toolkit.list \
  | sed 's#deb https://#deb [signed-by=/usr/share/keyrings/nvidia-container-toolkit-keyring.gpg] https://#g' \
  | sudo tee /etc/apt/sources.list.d/nvidia-container-toolkit.list
sudo apt-get update && sudo apt-get install -y nvidia-container-toolkit
sudo nvidia-ctk runtime configure --runtime=docker && sudo systemctl restart docker
docker run --rm --gpus all ubuntu nvidia-smi
```

### Step 5: Unpack the bundle, sign in to the registry, create `.env` [Server]
```bash
sudo mkdir -p /opt/spi && sudo chown $USER /opt/spi
tar -xzf ~/spi-deploy.tar.gz -C /opt/spi && cd /opt/spi
chmod +x deploy/caddy/update-cloudflare-ips.sh deploy/backup/spi-backup.sh

docker login ghcr.io -u <DEPLOYER_GITHUB_USERNAME>     # paste a read:packages token at the prompt

cp deploy/cloud/server.env.example .env
DBPASS=$(openssl rand -hex 24)
sed -i "s|^POSTGRES_PASSWORD=.*|POSTGRES_PASSWORD=$DBPASS|; s|^SPI_TAG=.*|SPI_TAG=<TAG_FROM_OWNER>|" .env
chmod 600 .env
```
- **CPU-only server:** remove `docker-compose.gpu.yml:` from `COMPOSE_FILE` in `.env`.
- **Registry login:** `docker login` stores the token in `~/.docker/config.json`. It is only needed for `pull`.
  You can sign out afterwards with `docker logout ghcr.io`.

### Step 6: Certificates and env files [Server]
```bash
sudo mkdir -p /etc/spi/secrets && sudo chmod 700 /etc/spi/secrets && cd /etc/spi/secrets
# Cloudflare Origin CA certificate and key from step 3.4 (paste each, then Ctrl+D)
sudo tee cf-origin.crt >/dev/null
sudo tee cf-origin.key >/dev/null
sudo chmod 644 cf-origin.crt && sudo chmod 600 cf-origin.key

# Internal CA + certificate for Caddy -> Web and Web -> API (names web, api, localhost)
sudo openssl req -x509 -newkey rsa:3072 -nodes -days 3650 -subj "/CN=SPI internal CA" -keyout spi-internal-ca.key -out spi-internal-ca.crt
sudo openssl req -newkey rsa:3072 -nodes -subj "/CN=spi-internal" -keyout spi-internal.key -out spi-internal.csr
printf 'subjectAltName=DNS:web,DNS:api,DNS:localhost\nextendedKeyUsage=serverAuth\n' | sudo tee spi-internal.ext >/dev/null
sudo openssl x509 -req -in spi-internal.csr -CA spi-internal-ca.crt -CAkey spi-internal-ca.key -CAcreateserial \
  -days 825 -extfile spi-internal.ext -out spi-internal.crt
sudo chown 1654:1654 spi-internal.key && sudo chmod 400 spi-internal.key   # UID 1654 = app user in the images
sudo chmod 644 spi-internal.crt spi-internal-ca.crt && sudo chmod 400 spi-internal-ca.key
openssl rand -base64 48 | sudo tee backup-passphrase >/dev/null && sudo chmod 400 backup-passphrase

# Env files from the templates
sudo cp /opt/spi/deploy/cloud/api.env.example /etc/spi/api.env
sudo cp /opt/spi/deploy/cloud/web.env.example /etc/spi/web.env
grep ^POSTGRES_PASSWORD= /opt/spi/.env | cut -d= -f2 \
  | sudo sh -c 'read p; sed -i "s|<SAME_AS_POSTGRES_PASSWORD>|$p|" /etc/spi/api.env'
sudo chmod 600 /etc/spi/api.env /etc/spi/web.env
/opt/spi/deploy/caddy/update-cloudflare-ips.sh
```
- **Caddy key permissions:** Caddy runs as root in its image, so the root-owned `cf-origin.key` is readable.
- **CA key:** move `spi-internal-ca.key` off the server once the certificates exist.
- **Gmail:** to enable email, edit `/etc/spi/api.env` and fill in the `Email__*` lines (step 12).
- **DeepSeek:** add `Ai__DeepSeek__ApiKey` only with the owner's approval.

### Step 7: Pull the images [Server]
```bash
cd /opt/spi
docker compose --profile tools pull          # spi-api, spi-web, spi-migrate, caddy, postgres, ollama
docker image ls | grep -E 'spi-(api|web|migrate)'
```
`denied` or `unauthorized` here means a registry access problem. Check that the token has `read:packages` and that
the deployer was given access to the three packages.

### Step 8: Start PostgreSQL and Ollama, download the models [Server]
```bash
docker compose up -d postgres ollama
docker compose ps                                       # postgres healthy
docker compose exec ollama ollama pull bge-m3           # embeddings (about 1.2 GB)
docker compose exec ollama ollama pull gemma4:e4b-it-qat # answers
docker compose exec ollama ollama list
```
The models are stored in the `ollama_models` volume and survive restarts and image updates.

### Step 9: Apply the database migrations [Server]
```bash
docker compose run --rm migrate
echo 'select "MigrationId" from "__EFMigrationsHistory" order by 1;' \
  | docker compose exec -T postgres sh -c 'psql -U "$POSTGRES_USER" -d "$POSTGRES_DB" -At'
```
**Expected:** 8 rows, ending with `20261220103052_HybridAiProviders` (smoke-tested 2026-12-28). On a fresh
server, the database owner is the `postgres` image's superuser, so the `vector` and `pg_trgm` extensions are
created by the migrations.

### Step 10: Start the app and enable start at boot [Server]
```bash
docker compose up -d
docker compose ps                                       # api, web healthy; caddy, ollama, postgres up
docker compose exec api dotnet SecurityPolicy.Api.dll check-config
sudo cp deploy/cloud/spi-compose.service /etc/systemd/system/ && sudo systemctl daemon-reload && sudo systemctl enable spi-compose
```
`check-config` never prints values. It shows `Environment: Production`, the connection string as `present` and
`App:PublicBaseUrl: https://spipolicy.site`.

### Step 11: First administrator [Server]
```bash
cd /opt/spi
read -rsp "New administrator password: " P; echo
printf '%s' "$P" | docker compose exec -T api dotnet SecurityPolicy.Api.dll bootstrap-admin \
  --email <ADMIN_EMAIL> --first-name <FIRST> --last-name <LAST> --password-stdin
unset P
```

### Step 12: Email [Server, optional]
Fill in the `Email__*` lines in `/etc/spi/api.env` (Gmail app password) and set `Email__Enabled=true`. Then:
```bash
docker compose up -d api && docker compose exec api dotnet SecurityPolicy.Api.dll check-config   # "Email configuration: COMPLETE"
```

### Step 13: Tests, OCR and backups
- **Tests:** run section 5.
- **OCR:** after T3 passes, set `DocumentProcessing__Ocr__Enabled=true` in `/etc/spi/api.env` and run
  `docker compose up -d api`.
- **Backups:**
  ```bash
  sudo cp /opt/spi/deploy/backup/spi-backup.service /opt/spi/deploy/backup/spi-backup.timer /etc/systemd/system/
  sudo systemctl daemon-reload && sudo systemctl enable --now spi-backup.timer
  sudo systemctl start spi-backup.service && journalctl -u spi-backup -n 20 --no-pager
  ```

## 5. Feature tests

Use two browser profiles (Administrator and Employee) and only fictional or public documents (for example the
fictional texts in `tests/Shared/TestDocuments.cs`, saved as PDF/DOCX, or public NIST PDFs). Run server commands
from `/opt/spi`. A shortcut for database checks:
```bash
q() { printf '%s\n' "$1" | docker compose exec -T postgres sh -c 'psql -U "$POSTGRES_USER" -d "$POSTGRES_DB" -At'; }
```

### T0: Ollama is loopback-only, and the network is isolated [Required]
```bash
# 1) The API can reach Ollama on its own loopback
docker compose exec api curl -s http://127.0.0.1:11434/api/version          # -> {"version":"0.40.19"}
# 2) The Web app cannot reach Ollama, but can reach the API
docker compose exec web bash -c 'timeout 3 bash -c "</dev/tcp/api/11434" && echo OPEN || echo CLOSED'   # -> CLOSED
docker compose exec web bash -c 'timeout 3 bash -c "</dev/tcp/api/7002"  && echo OPEN || echo CLOSED'   # -> OPEN
# 3) Caddy cannot reach the API or the database (it is not on the backend network)
docker compose exec caddy sh -c 'nc -z -w 3 api 7002 && echo OPEN || echo CLOSED'                         # -> CLOSED
docker compose exec caddy sh -c 'nc -z -w 3 postgres 5432 && echo OPEN || echo CLOSED'                    # -> CLOSED
# 4) Nothing but 443 is published on the host
sudo ss -ltnp | grep -E ':(443|5432|5433|7001|7002|11434)\b'     # only :443 (docker-proxy)
# 5) The API started, so its loopback validation passed
docker compose logs api | grep -i "loopback" || echo "no loopback validation errors"
```
**Success:** exactly the results shown in the comments.

### T1: Public HTTPS through Cloudflare and origin lockdown [Required]
```powershell
# On your PC
curl.exe -sI https://spipolicy.site/Account/Login        # HTTP/2 200, "server: cloudflare", "cf-ray:", "content-security-policy:", "strict-transport-security:"
curl.exe -sI http://spipolicy.site/                       # 301 to https:// (Cloudflare "Always Use HTTPS")
curl.exe -sk --max-time 5 --resolve spipolicy.site:443:<SERVER_IP> https://spipolicy.site/   # must time out: origin accepts only Cloudflare
```
On the server: `docker compose logs web | grep -i certificate` must show no certificate errors (proves Web → API
trust).

### T2: Sign-in, real client IP and rate limits [Required]
1. **[Browser]** Open `https://spipolicy.site/cdn-cgi/trace` and note `ip=`. This is your address as Cloudflare
   sees it.
2. **[Browser]** Sign in as the administrator.
   **Success:** dashboard; DevTools → Application → Cookies shows `__Host-spi.session` as Secure and HttpOnly.
3. **[Browser]** Admin → Audit logs: the sign-in event shows **the same IP as step 1**, not `172.30.x.x`.
4. **[Server]** Caddy saw the same address:
   `docker compose logs caddy | grep -o '"client_ip":"[^"]*"' | tail -3`.
5. **[Browser]** Lockout: five wrong passwords on a test account → locked for 15 minutes, with a generic message.
6. **[Browser]** Rate limit: 11 quick sign-in attempts with made-up emails → "Too many attempts". Then sign in from
   another network (for example phone mobile data) → not blocked. This proves the limit is per client and not
   shared.
7. **[Browser]** MFA: My profile → Sign-in security → set up an authenticator; sign out and in again.
   **Success:** the second step is required.

### T3: OCR of a scanned document [Required to enable OCR]
```bash
# On the server: make an image-only PDF (fictional text)
sudo apt-get install -y imagemagick img2pdf
convert -size 1700x2200 xc:white -fill black -pointsize 56 \
  -annotate +150+300 'FICTIONAL TEST POLICY' -annotate +150+420 'Passwords must be at least 14 characters.' scan.png
img2pdf scan.png -o /tmp/scanned-test.pdf
# Copy it to your PC:  scp <user>@<SERVER_IP>:/tmp/scanned-test.pdf .
```
1. Temporarily set `DocumentProcessing__Ocr__Enabled=true` in `/etc/spi/api.env` and run `docker compose up -d api`.
2. **[Browser]** Admin → Document management → upload `scanned-test.pdf` (Internal, any category).
3. **[Server]** Check the jobs and logs:
   ```bash
   q 'select "Status", count(*) from "DocumentProcessingJobs" group by 1;'
   docker compose logs api | grep -iE 'ocr|tesseract' | tail -20
   ```
4. **Success:** the job is `Completed`. The document's processing details show OCR text with a confidence value,
   and searching for `14 characters` finds it.
5. **Failure:** the API logs "OCR worker failed", or the document stays `RequiresOcr`. The native-library
   links in the API Dockerfile (section 3.2) did not load on this server, although they worked in the image test. Set `DocumentProcessing__Ocr__Enabled=false` again,
   record the error, and decide with the owner. Digital PDF and DOCX processing is not affected.

### T4: Document upload, processing, permissions and search [Required]
1. **[Browser]** Admin → Categories → create "Test". Then Document management → upload one digital PDF and one
   DOCX (fictional), classification Internal.
2. **[Server]** Check processing, indexing and storage:
   ```bash
   q 'select "Status", count(*) from "DocumentProcessingJobs" group by 1;'      # Completed
   q 'select "Status", count(*) from "EmbeddingJobs" group by 1;'              # Completed
   docker compose exec api sh -c 'find /data/documents -type f | wc -l'        # > 0 (files on the volume)
   ```
3. **[Browser]** Admin → AI and indexing shows the embedding space `ollama/bge-m3/1024` with no failed jobs.
4. **[Browser]** Search, as Employee:
   - Keyword: `password`.
   - Semantic: `how long must passwords be`.
   - Hybrid: `AC-2` (if a NIST SP 800-53 PDF is uploaded).

   **Success:** relevant results with highlights; no scores shown.
5. **[Browser]** Permissions: set one document to Restricted with no grant for the employee. As Employee, check
   the library, search, the assistant, and the document URL opened directly.
   **Success:** invisible everywhere; the direct URL returns 404.
6. **[Browser]** Upload a file larger than 10 MiB → rejected with a clear message.

### T5: AI answers [Required]
1. **[Browser]** As Employee → AI Assistant → "What is the minimum password length?"
   **Success:** structured answer with S-labels, sources and the provider label "Local". Note the time.
2. **[Server]** `docker compose exec ollama ollama ps` shows `gemma4:e4b-it-qat` loaded, with `100% GPU` on a GPU
   server.
3. **[Browser]** Ask a follow-up ("Does that apply to administrators?"), then a question no document covers.
   **Success:** context is kept; the uncovered question gets the fixed "insufficient evidence" reply.
4. **[Browser]** Click a citation → the exact passage is shown. Revoke the employee's access and reload → hidden
   or 404.
5. **[Browser]** Ask 5 different questions and note the times (development baseline: median 4.4 s, p95 9.2 s on an
   RTX 5070; `docs/development/phase-6-evaluation-report.md`). Times above about 2 minutes would hit Cloudflare's
   524 timeout.
6. **Hybrid (only with owner approval):**
   - Admin → AI provider settings → Test DeepSeek, without the billable test prompt.
   - Switch to Hybrid and ask one question.
   - **Success:** answer labelled DeepSeek; one usage row with an estimated cost; switching back to Local works
     without a restart.

### T6: Email [Required if email is enabled]
1. **[Browser]** Admin → Email diagnostics → run the connection check. **Success:** OK, and no secrets shown.
2. **[Browser]** Admin → Users → invite a test mailbox you own.
   **Success:** the email arrives; the link starts with `https://spipolicy.site/` (from `App:PublicBaseUrl`); the
   account can be activated.
3. **[Browser]** "Forgot password" for that account. **Success:** a working reset link; the old password stops
   working.
4. **[Server]** `docker compose logs api | grep -i smtp | tail` shows no failures. Passwords and links are never
   logged.

### T7: Restart recovery [Required]
```bash
# a) API restart: data and keys persist
docker compose restart api && sleep 20 && docker compose ps api           # healthy
# b) Web restart: users must sign in again (in-memory ticket store); MFA still works afterwards
docker compose restart web
# c) Ollama restart: check that the API still has its network (shared namespace)
docker compose restart ollama && sleep 10
docker compose exec api curl -s http://127.0.0.1:11434/api/version || echo "API lost its network"
#    If it failed:  docker compose up -d --force-recreate api
# d) Full reboot
sudo reboot
# ... reconnect, then:
cd /opt/spi && docker compose ps                                      # all services up; api/web healthy
docker compose exec api curl -s http://127.0.0.1:11434/api/version
```
**[Browser]** After the reboot:
- sign in, and complete MFA if it was set up;
- open a document uploaded before the reboot and download it (if you have Download permission);
- ask one assistant question;
- open an invitation link that was sent before the restarts.

**Success:** all of these work. Documents, Data Protection keys and the database survive on named volumes.

(a)–(c) and a full stop/start passed in the local smoke test (2026-12-28). (d) is a real reboot of the cloud server
and depends on `spi-compose.service` being enabled (step 10); if it fails, run `docker compose up -d --force-recreate`.

### 5.1 Other features (quick checks) [Optional]

| Feature | Test | Success |
|---|---|---|
| Versions and comparison | Upload a new version; Compare | Only the current version is searchable; diff shown |
| Bookmarks and notifications | Bookmark a document; publish a new version | Notification appears; it respects permissions |
| Usage analytics | Admin → Assistant usage | Aggregates only |
| AI evaluation | Admin → AI evaluation → small fictional dataset → Local run | Run completes (no paid Hybrid run without approval) |
| Archive and permanent delete | Archive, then delete with typed title | Removed; audit entry |
| Arabic | Arabic search and question on a fictional Arabic document | Works (quality limited) |
| Mobile | Open on a phone | Responsive layout |
| Backup | `sudo systemctl start spi-backup.service` | `/srv/spi-backups/spi-*.tar.gpg` created |

---

## 6. Operations

### 6.1 Logs
| What | Command |
|---|---|
| API (includes all workers) | `docker compose logs -f api` |
| Web | `docker compose logs -f web` |
| Caddy (JSON access log with `client_ip`) | `docker compose logs -f caddy` |
| PostgreSQL / Ollama | `docker compose logs -f postgres` / `docker compose logs -f ollama` |
| Backups | `journalctl -u spi-backup` |
| Application audit trail | Admin → Audit logs |

Logs rotate at 5 × 10 MB per container (overlay `x-logging`). The application never logs passwords, tokens or
document text; do not raise log levels to Debug. Cloudflare's dashboard shows edge analytics and blocked requests.

### 6.2 Redeploy
```bash
cd /opt/spi
sudo systemctl start spi-backup.service           # backup before every release
sed -i 's/^SPI_TAG=.*/SPI_TAG=<NEW_TAG>/' .env     # tag printed by scripts/Publish-Images.ps1
docker compose --profile tools pull
docker compose run --rm migrate                   # applies new migrations (no-op if none)
docker compose up -d api web caddy
docker compose ps && docker compose exec api dotnet SecurityPolicy.Api.dll check-config
```
- Then run T1, T2 (sign-in) and T5 (one question).
- A Web restart signs users out, so announce a short maintenance window.
- If you change the `ollama` service, run `docker compose up -d --force-recreate ollama api`.

### 6.3 Roll back a failed release
1. **Code only:**
   - set the previous tag: `sed -i 's/^SPI_TAG=.*/SPI_TAG=<PREVIOUS_TAG>/' .env`;
   - run `docker compose up -d api web`.

   The images for earlier tags stay on the server and in GHCR. Keep at least the last three tags.
2. **Migration problem:** migrations are additive (`CLAUDE.md`), so the previous code usually still runs. If not,
   restore the backup taken before the release:
   ```bash
   cd /srv/spi-backups && gpg --batch --pinentry-mode loopback --passphrase-file /etc/spi/secrets/backup-passphrase \
     -d spi-<STAMP>.tar.gpg | tar -x
   cd /opt/spi && docker compose stop web api
   docker compose exec -T postgres sh -c 'pg_restore -U "$POSTGRES_USER" -d "$POSTGRES_DB" --clean --if-exists' < /srv/spi-backups/<STAMP>/db.dump
   docker compose up -d api web
   ```
3. **Documents or keys damaged** (rare; releases do not change them). Restore one volume:
   ```bash
   docker run --rm -v securitypolicy_spi_documents:/v -v /srv/spi-backups/<STAMP>:/b alpine:3 \
     sh -c 'rm -rf /v/* && tar -C /v -xzf /b/spi_documents.tar.gz'
   ```
   Do the same for `spi_api_keys` and `spi_web_keys`.
4. **[Optional, recommended]** Practise a restore on a separate test server once. Never test a restore on the
   live server.

### 6.4 Keep Cloudflare ranges current
Cloudflare asks that trusted-range lists are kept up to date. Monthly:
```bash
/opt/spi/deploy/caddy/update-cloudflare-ips.sh && docker compose restart caddy
```
Update the provider firewall rule from the same lists.

### 6.5 Optional hardening
- **Authenticated Origin Pulls:** enable in Cloudflare, download the CA certificate from the
  [AOP setup page](https://developers.cloudflare.com/ssl/origin-configuration/authenticated-origin-pull/set-up/zone-level/),
  mount it into Caddy, and add `client_auth { mode require_and_verify; trust_pool file <ca-file> }` inside the
  site's `tls` block.
- **No provider firewall:** add `DOCKER-USER` rules (iptables backend), then persist them with
  `iptables-persistent`. Repeat with `ip6tables` for IPv6
  ([Docker docs](https://docs.docker.com/engine/network/packet-filtering-firewalls/)):
  ```bash
  sudo iptables -I DOCKER-USER -p tcp -m conntrack --ctorigdstport 443 --ctdir ORIGINAL -j DROP
  for r in $(curl -fsS https://www.cloudflare.com/ips-v4); do
    sudo iptables -I DOCKER-USER -p tcp -m conntrack --ctorigdstport 443 --ctdir ORIGINAL -s "$r" -j ACCEPT
  done
  ```
- A least-privilege database role, Data Protection key encryption on Linux, a Web health endpoint, pinned image
  digests, and a sandbox for the OCR worker (`docs/architecture/ocr.md`).

---

## 7. Findings, assumptions and open questions

### Confirmed (repository)
- Two ASP.NET Core apps. All background work runs inside the API process, and OCR runs as a child process.
  PostgreSQL 17 with pgvector and pg_trgm. Ollama is validated as loopback-only. Migrations are manual. The app
  supports **single instance only** (in-memory ticket store and email queue).
- Containers need `AllowedHosts`, storage and key paths, `App:PublicBaseUrl` and HTTPS endpoints set through
  environment variables. No API code change is needed.
- Correct client IPs need the Web forwarded-headers change (3.3). The API already supports a configurable trusted
  proxy.

### Confirmed by a local build and smoke test (2026-12-28, Docker Desktop, fictional data, no GPU, no models)
- The three images build. They contain no secrets and run as UID 1654.
- OCR works inside the API image with the library links (95% confidence on a fictional scanned page).
- The migration bundle applied all 8 migrations to an empty pgvector database.
- With the cloud overlay:
  - `api` and `web` became healthy;
  - only Caddy published a port;
  - the API reached Ollama on `127.0.0.1:11434`;
  - Web, PostgreSQL and Caddy could not reach Ollama, and Caddy could not reach the API or database;
  - Web → API HTTPS with the internal CA worked (`SSL_CERT_FILE`).
- Through Caddy, the login page returned 200 with the CSP, HSTS and `__Host-` cookies, and `www` redirected to the
  apex domain.
- A fictional administrator signed in.
- The audit IP was Caddy's address (`172.30.1.10`), which confirms change 3.3 is needed.
- An Ollama restart and a full stop/start recovered; data and keys persisted.
- **Not tested locally:** AI answers (no models were downloaded), email, a real Cloudflare zone, a GPU, and a
  server reboot. These are covered by T1, T2, T5, T6 and T7 (d) on the server.

### Assumptions (each with a test)
| Assumption | Test |
|---|---|
| The stack starts correctly after a real reboot (via `spi-compose.service`) | T7 (d) |
| SMTP (API) still trusts public CAs (the API does not set `SSL_CERT_FILE`) | T6 |
| The deployer's token and package access allow `docker compose pull` | Step 7 |
| Answer times on the chosen GPU stay well under Cloudflare's timeout | T5 (5) |
| `{client_ip}` equals the visitor IP from Cloudflare | T2 (3), (4) |

### Open questions for the owner
1. Approval to host company data on this provider and region, with Cloudflare in the path (PDPL review).
2. Hybrid AI in the cloud: yes or no, and the spending limit.
3. Review and commit the files in section 3.1, and approve the Web code change 3.3 before publishing images.
4. Package visibility: keep the GHCR packages private (recommended) and decide who gets read access.
5. Backup off-site target and retention.
6. Whether administrator MFA should be enforced before going public.
7. Whether the .NET 10 LTS upgrade must come first.

---

## 8. Launch checklist

**Decisions and repository**
- [ ] [Required] Owner approval for cloud hosting and Cloudflare; PDPL review started
- [ ] [Required] Files from section 3.1 reviewed and committed by the owner; change 3.3 applied with tests; `dotnet test` green
- [ ] [Required] Images published with `scripts/Publish-Images.ps1`; packages private; deployer has read access; bundle `spi-deploy.tar.gz` sent
- [ ] [Required] Hybrid AI decision recorded (default: Local only)

**Cloudflare and server**
- [ ] [Required] `spipolicy.site` zone active; `@` and `www` records proxied; SSL **Full (strict)**; Always Use HTTPS; TLS 1.2 minimum
- [ ] [Required] Origin CA certificate created; Rocket Loader and Email Obfuscation off; Pseudo IPv4 off
- [ ] [Required] Server with a persistent disk; provider firewall allows 443 only from Cloudflare and 22 only from you
- [ ] [Required] Docker, Compose v2.24+, NVIDIA toolkit; `docker run --gpus all … nvidia-smi` works

**Configuration**
- [ ] [Required] `/opt/spi/.env` (600), `/etc/spi/api.env` and `/etc/spi/web.env` (600), `/etc/spi/secrets` (700) created
- [ ] [Required] Internal CA and certificate created; key owned by UID 1654; CA key moved off the server
- [ ] [Required] `docker login ghcr.io` with a `read:packages` token; `cloudflare-trusted.caddy` generated

**Bring-up**
- [ ] [Required] Images pulled (step 7); postgres healthy; `bge-m3` and `gemma4:e4b-it-qat` downloaded (step 8)
- [ ] [Required] 8 migrations applied (step 9)
- [ ] [Required] api and web healthy; `check-config` OK; `spi-compose.service` enabled (step 10)
- [ ] [Required] Administrator bootstrapped (step 11)
- [ ] [Optional] Email configured; `check-config` shows COMPLETE (step 12)

**Tests**
- [ ] [Required] T0 loopback and isolation · T1 HTTPS and origin lockdown · T2 sign-in, real IPs, rate limits
- [ ] [Required] T4 upload, search, permissions · T5 AI answers · T7 restart recovery
- [ ] [Required if used] T3 OCR (otherwise leave OCR disabled) · T6 email
- [ ] [Optional] Section 5.1 checks

**Operations**
- [ ] [Required] Backup timer enabled; first encrypted backup created; passphrase stored safely; off-site copy configured
- [ ] [Required] Redeploy and rollback procedure tried once (sections 6.2 and 6.3)
- [ ] [Required] Only fictional or public documents until the owner approves real data
- [ ] [Optional] Monthly Cloudflare range update scheduled; hardening from 6.5

---

## Sources
- Cloudflare:
  - [restoring visitor IPs](https://developers.cloudflare.com/support/troubleshooting/restoring-visitor-ips/restoring-original-visitor-ips/)
  - [HTTP headers](https://developers.cloudflare.com/fundamentals/reference/http-headers/)
  - [Full (strict)](https://developers.cloudflare.com/ssl/origin-configuration/ssl-modes/full-strict/)
  - [Origin CA](https://developers.cloudflare.com/ssl/origin-configuration/origin-ca/)
  - [Authenticated Origin Pulls](https://developers.cloudflare.com/ssl/origin-configuration/authenticated-origin-pull/set-up/zone-level/)
  - [Error 524](https://developers.cloudflare.com/support/troubleshooting/http-status-codes/cloudflare-5xx-errors/error-524/)
  - IP ranges: <https://www.cloudflare.com/ips-v4>, <https://www.cloudflare.com/ips-v6>
- Caddy: [global options](https://caddyserver.com/docs/caddyfile/options), [reverse_proxy](https://caddyserver.com/docs/caddyfile/directives/reverse_proxy)
- Docker:
  - [Compose services](https://docs.docker.com/reference/compose-file/services/)
  - [merge rules and `!reset`](https://docs.docker.com/reference/compose-file/merge/)
  - [packet filtering and firewalls](https://docs.docker.com/engine/network/packet-filtering-firewalls/)
  - [install on Ubuntu](https://docs.docker.com/engine/install/ubuntu/)
- Microsoft:
  - [proxies and load balancers](https://learn.microsoft.com/en-us/aspnet/core/host-and-deploy/proxy-load-balancer)
  - [forwarded-headers breaking change](https://learn.microsoft.com/en-us/aspnet/core/breaking-changes/8/forwarded-headers-unknown-proxies)
  - [Kestrel endpoints](https://learn.microsoft.com/en-us/aspnet/core/fundamentals/servers/kestrel/endpoints)
  - [cross-platform cryptography](https://learn.microsoft.com/en-us/dotnet/standard/security/cross-platform-cryptography)
- GitHub: [working with the Container registry](https://docs.github.com/en/packages/working-with-a-github-packages-registry/working-with-the-container-registry)
- AWS (server example): [G-instance quota](https://repost.aws/knowledge-center/ec2-on-demand-instance-vcpu-increase)
