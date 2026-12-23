# Ilmarinen tray

A tray icon for a desktop that is also an Ilmarinen worker. It shows whether the worker is running a job, and has a menu item to punt the job, if it is marked idempotent. Punting stops the run and puts the job back in the queue, as `ilmarinen punt` does.

It talks to the server's public REST API (the port the web UI is on), not to the worker, so the desktop must be able to reach that port. It polls every 5 seconds.

## Install (KDE on Arch or Manjaro)

Needs the .NET 9 SDK to build. The result is self-contained, so the desktop doesn't need a .NET runtime.

```bash
./install.sh --server http://ilmarinen.example:8080 --worker <worker name>
```

`--worker` is the name the worker was registered under, as the Workers page shows it. It isn't necessarily the host name. Pass `--worker` more than once to watch several workers on the same host.

The script builds into `~/.local/share/ilmarinen-tray`, writes `~/.config/autostart/ilmarinen-tray.desktop` so the tray starts at every login, and starts it now. Run it again to update or reconfigure. To remove the tray, delete those two paths and quit it from its menu.

## The menu

- Each worker gets a status line: idle, running, paused, held back (machine in use, going to sleep, shutting down), not connected, or that the server can't be reached.
- Each job it is running gets three lines:
  - the job's name and when it started;
  - **Punt**, which says where the job would go next: another worker, the queue, or straight back here. If it would come straight back, the server refuses, and the item becomes **Punt anyway**.
  - **Open job page**.

A punt only requeues the job. To keep this machine free while you use it, enable the worker's in-use detection (see the worker deploy READMEs); a plain punt leaves the worker free to take the next job.

## Logs

The first run, started by the install script, logs to `~/.local/state/ilmarinen-tray.log`. Started at login, the tray logs to the session's journal: `journalctl --user -b | grep ilmarinen-tray`.
