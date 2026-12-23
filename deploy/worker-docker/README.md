# Ilmarinen Worker — Docker Compose Deployment

Runs an Ilmarinen worker on any host with Docker. This is the non-NixOS counterpart to [`../worker-nix/`](../worker-nix/); use that one for a NixOS target.

If you'd rather not rebuild this host on every server deploy, see [`../workerlauncher-docker/`](../workerlauncher-docker/): a self-updating mode where the worker downloads its code from the server. It trades away this mode's guarantee that the server can never push code to the worker host — read its README's trust section before switching.

The worker is a *client* — it makes outbound connections to the server and needs no inbound ports of its own.

## Prerequisites

- Docker with Compose v2 (`docker compose version`), Engine 28 or later (`docker version`). Older engines let each job's network take over the worker container's default route, so a connection the worker opens mid-job dies silently when the job ends.
- Network access from this host to the server's **worker port** (see below).
- Enough headroom to build .NET from source: the SDK image alone is ~850 MB on disk, and the build is memory-hungry. The smallest VPS tiers will OOM-kill the compiler with a confusing error.

## The server must publish its worker port

The worker connects to the server's worker port (8081 by default), **not** the public port. Connection refused in `docker compose logs` here almost always means that port isn't reachable from this host.

**If the worker is on the same host as the server** (running [`../server-docker/`](../server-docker/)), don't publish anything. Put `ILMARINEN_SERVER_URL=http://server:8081` in `.env` and add the same-host overlay, which joins the server's Compose network:

```bash
docker compose -f docker-compose.yml -f docker-compose.same-host.yml up -d --build
```

The server's ports stay bound to loopback, so its unauthenticated API and hub never touch the host's interfaces. This is the safest arrangement, and it's the one to prefer.

**If the worker is on a different host**, the server has to publish 8081 somewhere this host can reach:
- Running `../server-docker/`: set `WORKER_BIND_ADDR` there to a **private** address (VPN/Tailscale/WireGuard). It binds loopback by default precisely so this is a conscious choice.
- Running the repo-root **dev stack**: it publishes only the public port. Add 8081 in the server host's gitignored `docker-compose.override.yml`:

  ```yaml
  services:
    server:
      ports:
        - "8081:8081"
  ```

The channel is unencrypted and carries a Git token — see Security — so a private network or a TLS-terminating proxy, never the open internet.

## Quick start

Register a worker on the server first (via the UI or `POST /api/workers`) and save the key it gives you.

```bash
git clone <repo> && cd ilmarinen/deploy/worker-docker
cp .env.example .env      # add ILMARINEN_SERVER_URL and ILMARINEN_WORKER_KEY
docker compose up -d --build
docker compose logs -f
```

Run every command from this directory — the `.env` file and the Compose project are resolved relative to it.

A healthy start logs its container ID, the discovered host workspace path, and a `Healthy` startup diagnostic. The worker only accepts jobs once that diagnostic passes, so if it reports unhealthy, read the diagnostic's message — it names the failing check.

## Upgrading

The server rejects workers outside the range of worker protocol versions it supports. That range usually spans several versions, so a classic worker can lag the server, but once the server's minimum passes the worker's version it must be rebuilt from a ref compatible with the server's (see the server's [Upgrading](../server-docker/README.md#upgrading)):

```bash
git pull                          # or: git checkout <the server's ref>
docker compose up -d --build
```

This recreates the container, which kills any job running on it — the step containers and the job's Docker network are orphaned rather than cleaned up. Check the server UI for a job on this worker before upgrading.

## Security

**The worker host is a trust boundary.** The worker needs the Docker socket to run pipelines, and it mounts that socket into every step container as well — so anyone who can submit a pipeline that lands on this worker effectively has root on this host. Point a worker only at a server whose job submitters you trust, and don't co-locate it with anything you care about.

**The worker↔server channel is unencrypted.** Worker authentication is an ECDSA challenge-response, which proves *identity* but provides no confidentiality: job logs and the per-job Git token both cross the wire in plaintext. Do not expose the worker port to the internet without TLS or a private network.

## Operations

**Disk.** Nothing here prunes anything. Pulled and built pipeline images accumulate, persistent workspaces grow, and a worker killed mid-job leaves its `ilmarinen-<guid>` network behind. Schedule a periodic `docker system prune -af --filter until=168h` and `docker network prune -f`. Pruning a live job's network is safe — the worker attaches itself to every job network, so one in use always has a container attached — but note that `system prune -af` also drops the cached .NET SDK build layers, so the next `--build` re-downloads them.

**Job container logs.** The `logging:` block in `docker-compose.yml` bounds the *worker's* logs, not those of the containers it spawns. Bound those at the daemon level in `/etc/docker/daemon.json`:

```json
{ "log-driver": "json-file", "log-opts": { "max-size": "10m", "max-file": "3" } }
```

**`docker compose down -v` deletes the `workspaces` volume**, and with it every persistent workspace on this host. Plain `down` is safe.

**One container per worker key.** Do not use `--scale`: replicas would share a single identity and a single workspace volume. A second worker on this host needs its own key, its own `.env`, and its own project name:

```bash
docker compose -p ilmarinen-worker-2 --env-file .env.worker2 up -d
```

**Architecture.** The server does not schedule by architecture. An arm64 worker in an otherwise amd64 fleet will intermittently fail pipelines that pin amd64 images.

**Hosts that sleep.** A host that suspends when idle will do so mid-job, dropping the worker's connection and orphaning the job. Add the `docker-compose.inhibit-sleep.yml` overlay to have the worker hold a logind inhibitor for the duration of each job:

```bash
docker compose -f docker-compose.yml -f docker-compose.inhibit-sleep.yml up -d --build
```

On a headless host, closing the lid still suspends and still kills the job — logind ignores sleep blockers for the lid switch by default. On a *desktop*, the power manager routes lid-close through the same call this blocks, so a running job will keep a lid-shut laptop awake; don't use the overlay on a laptop that travels with jobs running. Linux hosts only, and only where D-Bus is actually running — see the overlay's comments for that and for the Docker Desktop and SELinux caveats. Without the overlay the worker behaves normally; its `host_sleep_inhibit` diagnostic step reports the capability as unavailable, which does not affect worker health.

**Machines people use.** On a desktop someone works at, add the `docker-compose.in-use.yml` overlay as well, and the worker takes no new jobs while that person is there:

```bash
docker compose -f docker-compose.yml -f docker-compose.inhibit-sleep.yml -f docker-compose.in-use.yml up -d --build
```

The machine is in use while there has been keyboard or mouse input in the last 30 minutes (`ILMARINEN_IN_USE_IDLE_MINUTES`), or another program holds a logind inhibitor keeping it awake, unless the screen is locked: locking it frees the machine at once. A job already running carries on, and a worker that has just started counts the machine as in use until the idle time has passed. The worker shows as *In use* on the workers page, and its log says what made it so (which device, which program, or the lock).

Whether a video or a call counts depends on the desktop passing the application's request on to logind, which not every desktop does: check by running `systemd-inhibit --list` while one plays. Block-mode `idle` or `sleep` entries count; delay-mode ones don't. If nothing shows up there, only input counts, and a long film with no input frees the machine after the idle time.

To have a worker take jobs even while someone is at the machine, set its mode to *Even in use* on the Workers page; it still reports being in use, and the server sends it jobs anyway. Going to sleep or shutting down still holds it. To have it give up the job it is running as well, the moment someone is at the machine, set its mode to *Punt when in use*: the server punts that job back into the queue, if it is marked idempotent; one that isn't runs on.

The overlay mounts the host's `/dev/input`, which is every keystroke on the host. The worker keeps only when input happened and on which device, but the container could read more, as it could already do anything as root through the Docker socket. The screen lock and inhibitors come over the D-Bus socket the sleep overlay mounts; without it, only input counts. (That socket alone also has the worker tell the server just before the host sleeps and reconnect as soon as it wakes, so no job is sent to a machine on its way to sleep.)

**File ownership.** Job containers run as the worker process's uid, which is root in this image (the NixOS worker runs as the unprivileged `ilmarinen` user). In a mixed fleet the same pipeline can leave differently-owned files in `/workspace` depending on which worker picked up the job.

## Troubleshooting

| Symptom | Cause |
|---|---|
| Compose refuses to start: `set ILMARINEN_SERVER_URL in .env` | No `.env`, or you ran Compose from a different directory. |
| Connection refused / timeout | The server isn't publishing its worker port, or a firewall is dropping it. See above. |
| Protocol version mismatch logged on repeat, forever | The worker's protocol version is outside the range the server supports: older than its minimum, or newer than the server. It retries rather than exiting, so this repeats until you rebuild — see Upgrading. |
| Crash-loops: `no Docker mount backs the workspace path` | The `workspaces` volume's destination and `ILMARINEN_WORKSPACE_PATH` disagree. They must be identical; that equality is how the worker finds the host-side path it bind-mounts into job containers. |
| Crash-loops: cannot connect to the Docker daemon | `/var/run/docker.sock` isn't mounted, or this host runs rootless Docker (whose socket lives elsewhere — unsupported here). |
| Startup diagnostic reports `docker_daemon failed` | The worker reached the daemon but a check against it failed; the diagnostic names the failing step. The worker stays online but takes no jobs until it passes. |
