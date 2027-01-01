# SimpleSync

SimpleSync synchronizes a folder across Windows, macOS, and Linux devices. A *mesh* is the shared folder identity; the *host* is just the device coordinating the current TCP session. There is no central server or permanent owner.

## Run

Check out [SimpleUpdate](https://github.com/zezba9000/SimpleUpdate) beside this repository, so `../SimpleUpdate/SimpleUpdate/SimpleUpdate.csproj` exists. The app references the updater core and links its Avalonia update button. From the SimpleSync repository root, with a .NET SDK that supports `net10.0`:

```sh
dotnet run --project SimpleSync
dotnet test SimpleSync.slnx
```

1. On one device, choose **Host**, select the folder, and share the displayed address. The default listen port is TCP `45830`.
2. On another device, choose **Join**, select a nearby host or enter its `IP:port`, then pick that device's local folder. LAN announcements use UDP `45831`; manual connections don't require discovery.
3. Choose **Sync now** on any connected device. The coordinator compares all participating folders and streams only changed files.
4. To change hosts, stop the session and choose **Host here** on a saved replica. Other devices can select their saved folder and join its new address. The original host can be offline, or rejoin as a client later.

Every device must run the same SimpleSync release (major, minor, and patch, as shown in the window title). Both sides check at connection time, whether you use LAN discovery or enter an address. Devices running a different release or an older build without version checks cannot join. Use **Check for updates** to bring devices to the same release, then reconnect.

To remove a mesh from this device, stop the session, select it under **Saved meshes**, then choose **Delete mesh…** and confirm. This removes its local settings and sync history, not the folder, its files, or the mesh on other devices.

### Trigger sync from a local script

While at least one peer is connected, a host or client accepts an empty `POST /sync` on IPv4 loopback. The command runs the same full mesh sync as **Sync now** and waits for it to finish.

```sh
curl --fail --show-error --silent --request POST http://127.0.0.1:45832/sync
```

A successful sync returns `204 No Content`. A busy session returns `409 Conflict`, and a failed round returns `500 Internal Server Error`. The listener closes when the last peer disconnects or the session stops. If port `45832` is in use, SimpleSync reports the problem and the mesh continues working.

Any local process can request a sync without credentials. The listener is never advertised or mapped through NAT. Requests with an `Origin` header or a host name other than `localhost` or `127.0.0.1` are rejected.

### Auto-sync

Check **Auto-sync** in the current mesh to enable it for the whole session. Any connected device can switch it on or off; a device joining an existing session inherits its setting. Starting a new host session always starts with Auto-sync off, even for a saved mesh.

Enabling Auto-sync or joining an enabled session triggers a catch-up sync when there are peers. After that, each device watches its shared folder and subfolders using operating-system notifications. Creates, edits, renames, and deletions are grouped into sync rounds; there is no periodic scan while idle. Turning Auto-sync off stops the watchers and pending automatic work without interrupting an active transfer. **Sync now** still works either way.

### Mesh filters

The current mesh has three shared settings:

- **Use .gitignore rules** (on by default) reads `.gitignore` files in the shared folder and its subfolders. For example, `build/` skips build directories, and `*.log` followed by `!keep.log` excludes logs except `keep.log`. No Git installation or repository is required.
- **Skip hidden files and folders** (on by default) excludes dot-prefixed names and entries marked hidden by the filesystem. `.gitignore` is still read for its rules even when the file itself is hidden and not copied.
- **Sync Git repository data (.git)** (off by default) includes repository history and project settings files even if hidden or matched by `.gitignore`. This includes root and nested `.gitignore` and `.gitattributes`, plus `.gitmodules`, `.mailmap`, `.git-blame-ignore-revs`, `.lfsconfig`, `.gitkeep`, `.git_archival.txt`, and `.gitreview`. Excluded parent folders are still skipped. This is not a wildcard for everything starting with `.git`: it does not force-include user files such as `.gitconfig` or `.git-credentials`. With the option off, the ordinary filters apply as before.

Each device evaluates its own folder. If any participant ignores a path, that round leaves every copy untouched: it is not uploaded, overwritten, or deleted. Removing the exclusion makes it eligible for sync again.

Changing a checkbox saves the setting on connected replicas, including when Auto-sync is off. Late joiners receive the saved settings, and a replica that becomes the next host keeps them. With Auto-sync on, changes prompt a new round; otherwise use **Sync now**.

#### What goes inside `.git`?

The Git option copies `HEAD`, shared refs (branches, tags, notes, etc.), `packed-refs`, loose and packed objects, shallow boundaries, and reftable data. It leaves local configuration and remote URLs, the staging index, hooks, loose reflogs, worktree links, in-progress merge/rebase state, `.lock` files, temporary packs, and rebuildable caches alone. A `.git` **file** pointing to a linked worktree or submodule is never followed or copied by this option. The policy follows Git’s [repository layout](https://git-scm.com/docs/gitrepository-layout) and [worktree rules](https://git-scm.com/docs/git-worktree).

This copies files, not Git transactions: sync one writer at a time for the same branch. The receiving checkout keeps its own index and config; staged changes and remote configuration aren't reproduced. For non-default repository formats (such as SHA-256 or reftable), initialize the receiving repo with the matching format. Objects stored only in external alternates, partial-clone remotes, or Git LFS are not materialized by SimpleSync.

## Publish a desktop build

Run `.\publish.bat` on Windows or `./publish.sh` on macOS/Linux (`build.bat` and `build.sh` still work). With no argument, either script publishes all seven self-contained Release builds under `artifacts/publish/<runtime-id>/`. The included .NET runtime is trimmed and debug symbol files are omitted. The target machine doesn't need a separate .NET runtime.

- `win` publishes `win-x64`, `win-x86`, and `win-arm64`.
- `mac` publishes `osx-arm64` (Apple Silicon) and `osx-x64` (Intel).
- `linux` publishes `linux-x64` and `linux-arm64`.

Pass a family or a single runtime ID to build less: `.\publish.bat win-arm64` or `./build.sh mac`. Distribute the whole output folder on Windows/Linux, or the `SimpleSync.app` bundle on macOS. Launch `SimpleSync.exe`, `SimpleSync`, or the `.app`, respectively. If copying from Windows strips Unix execute permissions, run `chmod +x SimpleSync` on Linux or `chmod +x SimpleSync.app/Contents/MacOS/SimpleSync` on macOS. The scripts do not sign or notarize releases.

To publish an updatable GitHub release, install Python 3 and sign in to the GitHub CLI (`gh`). From the repository root run `.\publish_to_github.bat 1.2.3` on Windows or `sh ./publish_to_github.sh 1.2.3` on macOS/Linux. For local archives without a GitHub login or upload, append `--package-only`, for example `sh ./publish_to_github.sh 1.2.3 --package-only`. Both forms set the version metadata in your checkout.

## Updating SimpleSync

Extract the release archive for your OS and architecture into its own writable location and keep the files (or macOS bundle) together. A source build or raw publish folder can check for updates, but installing requires the `simpleupdate.files.json` manifest from a release package. SimpleSync quietly checks its GitHub releases on startup. If a newer build is available, **Check for updates** at the top of the window changes to **Update available…**. Click the button at any time for a result, including when you’re offline.

Let any sync finish first: restarting closes this device’s mesh session and interrupts in-progress transfers. Choose **Not now** to stay in the session. Only **Install and restart** starts the download; leave SimpleSync running and the updater will relaunch it. Reopen your saved mesh to host or join again.

## What survives a host change?

Every participating device saves the same mesh ID, successful UTC sync time, file manifest, and history of deleted paths. Reopening or switching roles doesn't reset these. When an older replica returns, the coordinator uses the newest available checkpoint, even if a joining client supplies it. Connecting alone never marks a folder as up to date.

Live files compete by UTC last-write time; if timestamps match but sizes differ, the longer file wins. A first-time absence isn't a deletion. A known deletion removes a stale copy, but a newer edit made while disconnected can restore the file. Different contents with identical size and timestamp are indistinguishable. Keep device clocks reasonably aligned. Empty directories and file permissions are not synchronized. A link or ambiguous filename stops the round rather than being followed or mistaken for a deletion.

Files are staged before publication. A failed transfer can be retried with a full sync; all participants' resulting manifests are checked before a new checkpoint is published. This is not a distributed transaction: if a device disconnects during checkpoint delivery, its saved time can lag until the next round.

## Network scope

All mesh TCP traffic uses TLS 1.2 or 1.3 with AES-GCM. This includes the version handshake, file names and contents, settings, and checkpoints. Encryption is automatic; connections that cannot negotiate AES-GCM are rejected without a plaintext fallback. Older plaintext builds must be updated on both devices. LAN discovery still broadcasts the friendly mesh name and TCP port in cleartext. Files on disk are unchanged.

The host generates a temporary, self-signed certificate for its session. This protects against passive network snooping, but does not verify who the other device is or restrict who can join. Use a trusted network or private VPN to prevent impersonation and unwanted joins. Optional NAT port mapping is off by default; enabling it can expose the folder to anyone able to reach the mapped port.
