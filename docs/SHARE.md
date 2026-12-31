# Share: setting it up and using it

Send files, texts and links from one device of the tailnet to another. The design and what comes next:
[PLAN-20261231-SHARE.md](PLAN-20261231-SHARE.md).

One machine is the **hub**: it takes everything and keeps what waits for a device that is away. Other machines **receive**.
A machine's settings are in `%USERPROFILE%\.wander\settings.json` (`~/.wander/settings.json` elsewhere); updates never touch them.

The hub, which can receive too:

```json
{ "Wander": { "Share": { "Hub": true, "Receive": true, "Store": "E:\\Wander\\Waiting", "Inbox": "E:\\Wander\\Inbox" } } }
```

Another machine:

```json
{ "Wander": { "Share": { "Receive": true, "HubUrl": "http://main-pc:8802" } } }
```

Start it with `Wander.Network share`. Without `share`, folder sync runs as well.

| Command | Does |
| --- | --- |
| `Wander.Network send photo.jpg --to laptop` | Sends files. Stopped halfway, the same command goes on from there |
| `Wander.Network send --text "…" --to laptop` | Sends a text; `--link` sends a link |
| `Wander.Network devices` | Who can receive, and who is there now |
| `Wander.Network waiting` | What is on its way, to and from this machine |
| `Wander.Network accept <id>`, `refuse <id>` | Answers an item that asks, or takes one back |

Settings, with what they are when not set:

| `Wander:Share:` | |
| --- | --- |
| `Store` | Where the hub keeps what waits. No default: choose a drive with room |
| `Inbox` | Where things arrive: `Downloads\Wander` |
| `MaxFileBytes`, `MaxWaitingBytes`, `MinFreeBytes` | 10 GB a file, 50 GB waiting in all, 20 GB always left free on the store's drive |
| `KeepDays` | 7: what nobody picked up by then is dropped |
| `Devices` | What a receiver does, by its name: `automatic`, `ask` or `never`, e.g. `{ "tablet": "ask" }` (set on the hub) |
| `ServersMaySend` | Names of tagged devices that may send. The others only receive |
| `Port`, `Names` | 8802; other names the hub is reached by, such as an https one |

Received things only arrive. Nothing is opened, run or overwritten, and on Windows files carry the "came from another
computer" mark.
