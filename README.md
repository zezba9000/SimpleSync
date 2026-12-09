# SimpleSync

SimpleSync synchronizes a folder across Windows, macOS, and Linux devices. A *mesh* is the shared folder identity; the *host* is just the device coordinating the current TCP session. There is no central server or permanent owner.

## Run

With a .NET SDK that supports `net10.0`:

```sh
dotnet run --project SimpleSync
dotnet test SimpleSync.slnx
```

1. On one device, choose **Host**, select the folder, and share the displayed address. The default listen port is TCP `45830`.
2. On another device, choose **Join**, select a nearby host or enter its `IP:port`, then pick that device's local folder. LAN announcements use UDP `45831`; manual connections don't require discovery.
3. Choose **Sync now** on any connected device. The coordinator compares all participating folders and streams only changed files.
4. To change hosts, stop the session and choose **Host here** on a saved replica. Other devices can select their saved folder and join its new address. The original host can be offline, or rejoin as a client later.

## What survives a host change?

Every participating device saves the same mesh ID, successful UTC sync time, file manifest, and history of deleted paths. Reopening or switching roles doesn't reset these. When an older replica returns, the coordinator uses the newest available checkpoint, even if a joining client supplies it. Connecting alone never marks a folder as up to date.

Live files compete by UTC last-write time; if timestamps match but sizes differ, the longer file wins. A first-time absence isn't a deletion. A known deletion removes a stale copy, but a newer edit made while disconnected can restore the file. Different contents with identical size and timestamp are indistinguishable. Keep device clocks reasonably aligned. Empty directories and file permissions are not synchronized. A link or ambiguous filename stops the round rather than being followed or mistaken for a deletion.

Files are staged before publication. A failed transfer can be retried with a full sync; all participants' resulting manifests are checked before a new checkpoint is published. This is not a distributed transaction: if a device disconnects during checkpoint delivery, its saved time can lag until the next round.

## Network scope

Use the TCP protocol on a trusted network or through a private VPN. It does not authenticate peers or encrypt file contents. Optional NAT port mapping uses the bundled `NATUtils` and is off by default; enabling it can expose the folder to anyone able to reach the mapped port. Hosting still works on the LAN if router mapping is unavailable.
