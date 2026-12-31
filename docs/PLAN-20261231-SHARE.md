# Share: send anything between our devices and apps

Thu, 31 Dec 2026 04:25. Status: **plan, nothing built yet.**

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
| Sending to a web app | Wanted, not sure yet: see "Open questions" |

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
| `name`, `size`, `type`, `sha256` | For files. The hash is optional when sending (a phone may be slow to work it out); Wander always computes its own |
| `data` | For the small kinds: the text, the link, or what to play and from which second |
| `expiresAt` | 7 days for files, text and links; 2 minutes for `continue` |
| `state` | `offered`, `uploading`, `waiting`, `delivered`, `refused`, `expired`, `failed` |

### Routes (`/share/v1`)

| Route | Does |
| --- | --- |
| `GET /me` | Which device is calling, by its tailnet name |
| `GET /devices` | Devices and apps that can receive, and whether they are there now |
| `POST /offers` | Makes an offer |
| `HEAD /offers/:id/content` | How much has arrived (`Upload-Offset`) |
| `PATCH /offers/:id/content` | The next piece, from that offset |
| `GET /offers/:id/content` | The content, with byte ranges so a download can resume |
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
- **Upload pieces** follow the names of the coming standard (Resumable Uploads for HTTP, still a draft in November 2026),
  kept to the part we need. Pieces of 8 MB.
- **New code only**: `Wander.Core/Share` (offers, rules, storage) and `Wander.Network/Share` (routes, page). A setting turns sync
  off, so a machine can run Share alone.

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
- Only the sender and the receiver see an offer. Logs hold ids, sizes and states, never names, text or links.

## Steps

Each one is usable by itself, and each ends with a check before the next starts.

### 1. The receiver, between two PCs
Offers, upload with resume, waiting items, inbox, rules, and a small command: `wander send <file> --to <device>`.
Also the first run of Wander between two real machines, which the roadmap still has open.
- **Done when** a 5 GB file survives pulling the network cable halfway and arrives with the same hash; an item sent to a machine
  that is off arrives when it comes back; a server is refused; two files with one name are both kept.
- **Measure** speed and time to the first byte against Tailscale's file sending and sftp. If Share is clearly slower, find out
  why before going on.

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

1. **Sending to a web app.** Our own apps are web apps, so step 5 covers them. Other people's sites cannot be reached from
   outside. The reverse is possible on Android and Windows: our page appears in their Share menu. Is that what was meant?
2. **Where waiting items are kept, and how much.** Suggested: a data drive with over 100 GB free, 50 GB at most in all, 20 GB a file.
   Never the system drive, and never a drive that is giving errors.
3. **The page's name**, which needs a certificate and an entry in the tailnet's names.
4. **While the main PC is off, nothing can be sent.** Accepted for now. A second machine could take over later.
