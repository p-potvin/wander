# Share: send anything between our devices and apps

Thu, 31 Dec 2026. Status: **step 1 is built and tried between two machines; steps 2 to 7 are not.** How to use it: [SHARE.md](SHARE.md).

Wander keeps folders the same on several machines. Share is a second feature beside it: send one thing, now, to one
device or one app. It uses what Wander already has (finding devices through Tailscale, knowing who is calling) and does
not change the sync engine.

## What was decided (operator, Thu, 31 Dec 2026)

| Question | Answer |
| --- | --- |
| What can be sent | Files and photos, links and text, "Continue here", things sent to one of our apps |
| iPhone and iPad | A web page first, a real iOS app later |
| Accepting | Automatic, like Tailscale's own file sending |
| Receiver off or closed | The item waits on the main PC, which runs Wander |
| Sending to a web app | Our own apps (step 5). The worry was that an item dies unseen in a browser: see "Safety" |
| Waiting items | A data drive, 10 GB a file at most, 50 GB in all. Films are sent as a link, not as a file |
| Name | Wander: it grows around Share, folder sync and team work stay as they are |

## How it works

Everything is an **offer** first. The receiver sees who sends what, and how big it is, before any of the content moves.
That is where our own code decides: accept, refuse, choose the folder, resume, or hand it to an app.

1. The sender posts the offer to Wander on the main PC.
2. Wander checks the sender and the rules, and answers with an id, or with a refusal and the reason.
3. The sender uploads the content in pieces. After a cut it asks how far it got and goes on from there.
4. Wander tells the receiving device. If it is not there, the item waits.
5. The receiver downloads it and confirms. Wander then deletes its copy.

Links, text and "Continue here" fit in the offer itself: steps 3 and 5 are skipped.

### An offer

| Field | Meaning |
| --- | --- |
| `id` | Given by Wander |
| `kind` | `file`, `text`, `link`, `continue`, `app` |
| `from` | The sending device. Always worked out by Wander, never taken from the request |
| `to` | A device, or an app on a device |
| `name`, `size`, `type`, `sha256` | For files. Wander always works the hash out itself; the sender's comes with the last piece (`Repr-Digest`) and must match. It is optional: a phone may be slow at it |
| `data` | For the small kinds: the text, the link, or what to play and from which second |
| `expiresAt` | 7 days for files, text and links; 2 minutes for `continue` |
| `state` | `uploading`, `waiting`, `delivered`, `refused`, `cancelled`, `expired`, `failed` |

### Routes (`/share/v1`)

| Route | Does |
| --- | --- |
| `GET /me` | Which device is calling, by its tailnet name |
| `GET /devices` | Devices and apps that can receive, and whether they are there now |
| `POST /offers` | Makes an offer |
| `HEAD /offers/:id/content` | How much has arrived (`Upload-Offset`) |
| `PATCH /offers/:id/content` | The next piece, from that offset |
| `GET /offers/:id/content` | The content, with byte ranges so a download can resume. `?follow=true`: also while it is still arriving |
| `POST /offers/:id/accept` | The receiver's yes, when it is set to ask |
| `POST /offers/:id/done` | The receiver has it: Wander's copy goes |
| `DELETE /offers/:id` | Cancelled by the sender, or refused by the receiver |
| `GET /offers` | What is waiting for the calling device, and what it sent |
| `GET /events` | A stream of what happens, for pages and apps that are open |

## Technical choices

- **Plain HTTP, no QUIC.** Tailscale already encrypts everything between devices, and iOS only goes on with a transfer in
  the background when it is HTTP. Devices at home answer in about 2 ms, so a faster connection start gains nothing.
- **An event stream (server-sent events), not WebSocket.** The home front door passes ordinary requests and streams, and
  drops WebSocket's upgrade. Our apps already use event streams.
- **A port of its own (8802), beside sync's 5555.** Sync speaks HTTP/2 without TLS, which browsers refuse. Share needs
  HTTP/1.1. It listens on the tailnet address and on this machine only.
- **An https name through the front door** for the web page. Notifications, the clipboard and offline pages only work over
  https. The front door already takes another program by name (`VW_FRONT_SITES`) and passes the caller's address on.
- **Who is calling** comes from the connection's address and Tailscale. The address in `X-Forwarded-For` counts only when the
  request comes from this machine, where the front door runs; otherwise any device could pretend to be another.
- **By device name, not by account.** All personal devices are on one Tailscale account, so the account does not say whose
  phone it is. The device name does. This is the rule the music server uses.
- **One connection a transfer.** Several at once were tried and are much slower here (see step 1).
- **Upload pieces** follow the names of the coming standard (Resumable Uploads for HTTP, still a draft in November 2026),
  kept to the part we need. Pieces of 16 MB.
- **New code only**: `Wander.Core/Share` (offers, storage, names) and `Wander.Network/Share` (routes, receiver, commands).
  `Wander.Network share` runs Share alone, without sync.
- **Other web sites** cannot use a browser of the tailnet to send things here: every change needs a header a page of another site
  cannot add, and requests under a name that is not ours are refused.

## Safety, since accepting is automatic

Automatic means the item **arrives**. It never means that something is opened or run.

- Files go to one inbox folder. Names are cleaned (no paths, no reserved names); a second file of the same name becomes
  `Name (2)`. Nothing is overwritten.
- Files get Windows' "came from another computer" mark, so programs are checked before they run.
- Links are shown, never opened by themselves.
- **Servers may receive but not send**, unless named in the settings. They are on the tailnet too, and some face the internet:
  one that is broken into must not be able to drop files on every device.
- Each device can be set to `automatic`, `ask` or `never`.
- An app decides for itself what it takes, and from whom. It gets the sender's device name with every item.
- One limit for a file and one for everything waiting; uploads stop when the drive gets low.
- **Nothing gets lost in a browser.** An item leaves the hub only when the receiver says it has all of it. The web page must
  not say so by itself: a download that Safari dropped would be gone. There the person says so, or it stays until it expires.
- Only the sender and the receiver see an offer. Logs hold ids, sizes and states, never names, text or links.

## Steps

Each one is usable by itself, and each ends with a check before the next starts.

### 1. The receiver, between two PCs: built (Thu, 31 Dec 2026)
Offers, upload with resume, waiting items, inbox, rules, and commands: `send`, `devices`, `waiting`, `accept`, `refuse`.

Tried for real, main PC to a laptop on Wi-Fi:
- A 5 GB file: the sender was killed at 1.39 GB and went on from there; on the way to the laptop the connection went silent
  for 30 seconds at 1.5 GB, and the laptop went on from there. Same hash at both ends. The silence came from a small relay
  between the two; **a real cable was not pulled yet**.
- A text, a link and two files of one name, sent while the laptop was not receiving, all arrived; the second file as `(2)`.
- A server cannot reach the hub at all: the tailnet already keeps servers away from the main PC. So servers cannot receive
  either, until that is opened for this port. The rule in the hub was tested with a made-up tailnet only.

| Main PC to laptop | 100 MB | 1 kB |
| --- | --- | --- |
| Share | 20 to 24 MB/s | 0.18 s, nearly all of it starting the program; a text from a running one took 0.05 s |
| Tailscale's file sending | 28 to 38 MB/s | 0.03 s |
| SFTP (scp) | 10 to 13 MB/s | 0.6 s |

Why Share is slower than Tailscale's: a bare web server reached the same 22 MB/s on this path, so it is what one Windows
connection gets through Tailscale over Wi-Fi, not our code. Tailscale's file sending probably does better because it runs inside
Tailscale itself. More connections made it worse (2: 8 MB/s, 4: 5, 8: 3). What we could change was changed: a file is passed on
while it is still arriving, instead of after. Two machines on a cable were not measured.

Not done: the first run of folder *sync* between two real machines, still open in the roadmap.

### 2. The web page
Pick files, photos or text, choose a device, see what is waiting. Works on phones, tablets and computers, and can be added to
the Home Screen. Keep it open while it uploads: iOS stops a page that is closed, and the upload then resumes the next time.
- **Done when** a photo goes iPhone to PC and PC to iPhone, and a video goes on after the phone was locked halfway.

### 3. Notifications
Web notifications say that something is waiting. On iPhone they need iOS 16.4 and the page on the Home Screen.
They pass through Apple's or Google's servers, encrypted, and say only "Something is waiting for you".
Apple asks for no paid developer account for this, unlike for push to a real app.
- **Done when** a locked iPhone shows one and a tap opens the item.

### 4. Continue here
The music app first, then streaming. An app's own server tells Wander which of its players are open, and passes the item to
the right one through the event stream it has. Apps' pages never talk to Wander directly: no extra permissions to set up.
- Music sends the song, the second and the queue. Streaming sends the title, season, episode and second.
- The sender pauses only once the receiver is playing. If nothing plays within 2 minutes, nothing changes.
- A phone may need one tap before sound starts: browsers block sound that starts by itself.
- **Done when** a song moves from the PC to a phone and back, less than 2 seconds off.

### 5. Send to an app
An app says which kinds it takes, for example audio files, or a torrent for its download queue. Wander lists it as somewhere to
send to. The app uses its normal import, with its own checks. One app at a time, music first.
- **Done when** an album folder sent from the laptop is in the music library, tagged like any other import.

### 6. Windows, where it is handy
"Send to > (device)" in Explorer's menu, paste and drag onto the dashboard, a notification with "Show in folder".

### 7. The iOS app
What the page cannot do: a place in the Share menu, and transfers that go on in the background.
Built like the music app: by hand on GitHub, installed with a sideloading tool.
- With a free Apple account it must be renewed every 7 days, and only 3 such apps can be on a device.
- To check before building: that the Share menu part works when signed with a free account.
- A paid Apple Developer account removes the weekly renewal and allows push to the app. Decide then, not now.

## Not planned

- **Bluetooth**: far too slow for media, and iPhone browsers have no access to it.
- **Raw TCP or UDP**: browsers cannot use them, and we would rebuild what HTTP does.
- **QUIC**: looked at again if step 1's measures, or use on a mobile network, show a problem HTTP cannot solve.
- **People outside the tailnet.**
- **Direct transfers between two devices**, without the main PC. Possible later when both run Wander; phones cannot do it.

## Open questions

1. **The page's name**, which needs a certificate and an entry in the tailnet's names.
2. **While the main PC is off, nothing can be sent.** Accepted for now. A second machine could take over later.
