# How TapQueue works

## The pieces

- **Queues** are what users print to. Each one looks like an ordinary
  [IPP Everywhere](https://www.pwg.org/ipp/everywhere.html) network printer at
  `ipp://<server>:8631/ipp/<queue-id>`, so Windows 11 prints to it with its built-in class driver.
  You choose the name users see in the print dialog. A queue holds its jobs for release, unless
  you make it print straight to one printer ([below](#queues-that-print-straight-away)).
- **Printers** are the physical printers jobs are released to, over IPP.
- **Users** have a client token for the tray app and any number of **badges**.
- **Release stations** are badge readers. Each one releases to one printer.

## A job's life

```
receiving ──▶ held ──▶ releasing ──▶ released
    │           │          │             │
    │           │          │             ├─(stopped at the printer before it prints)──▶ canceled
    │           │          │             └─(the printer gives up on it)──▶ held, with the error
    │           │          └─(printer refused, unreachable or stopped)──▶ held, with the error
    │           ├─(user deletes it)──▶ canceled
    │           └─(hold_hours pass)──▶ expired
    └─(client cancels, or still arriving after an hour)──▶ canceled
```

- The server stores the document (usually PDF) together with the options chosen in the print dialog
  (copies, page ranges, orientation…) and replays them when it releases the job.
- As soon as a job has fully arrived, the server tells Windows it's **completed**. From Windows'
  point of view it has been delivered, so it doesn't sit in the user's local print queue for hours.
- Releasing sends jobs oldest first. If a printer answers "busy", the server retries for up to two
  minutes. A job that can't be sent goes back to **held**, so the user can try another printer.
- **Released means the printer took the job, not that it printed.** So the server keeps asking the
  printer about each job it released (IPP Get-Job-Attributes, every 5 seconds) and keeps the
  document until the printer says how it ended. The console, `tapqueue-admin jobs` and the tray
  show such a job as **printing** and then **printed**.
  - A job the printer **aborts** (a document it can't render, a fault) goes back to **held** with
    the printer's reason, as if it had never been released: it counts against no page limit and
    can be released again, there or at another printer.
  - A job someone **stops at the printer's own panel** gives back the pages that didn't print, by
    the same rules as deleting it from the tray (below).
  - A job waiting behind a paper jam or an empty tray is neither. The printer carries on with it
    once that's fixed, so it stays **printing**.
  - A printer that gives its jobs no number, forgets them before it can be asked, or can't be
    reached for a day leaves the job simply **released**, and the document is deleted then.
- Otherwise the document is deleted from disk when the job is canceled or expires.
- The person a job belongs to can delete it from the tray app's **My print queue**. A held job is
  simply dropped; it never counted against a page limit. One that was already released is stopped
  at the printer, if the printer still has it (IPP Cancel-Job, as the person who printed it), and
  the pages that didn't print are given back: all of them if the printer hadn't started, and the
  job then counts as **canceled**; the rest if it was part way and says how many it printed
  (`job-impressions-completed`). A printer that had started and doesn't say gives nothing back,
  since otherwise a job stopped on its last page would print for free. Reports and page limits
  count what's left. A job that has finished printing can't be deleted.

## What a queue offers

A queue is what Windows (or CUPS) takes for a printer, and what it reports about itself decides
what the print dialog offers. It's put together from what the real printers say they can do, which
the server asks along with their health:

- **Document formats** are the ones every printer takes (of PDF, JPEG, PWG and Apple raster). The
  PC picks a format before anyone knows where the job will print, and the server passes documents
  on as they are; it doesn't convert them. A printer that takes none of what the queue offered
  still refuses the job at release, and the job stays held.
- **Paper sizes, trays, paper types, finishing and resolutions** are whatever any printer offers.
  A job that asks for a paper size is only released at a printer that has that size: anywhere
  else the release is refused with the reason and the job stays held.
- **Colour and two-sided** are offered when the queue's own settings allow them and some printer
  can do them. A colour or two-sided job released at a printer that can't still prints, in black
  and white or on one side; the tray says so, and the job is recorded as it came out, so reports
  don't count colour pages that weren't.

### A queue's rules

What a queue insists on, whatever the PC asked for (console → **Queues** → **Edit**, or
`tapqueue-admin queues edit`):

- **Black and white only.** A queue that doesn't offer colour (`--color off`, the default) prints
  everything in black and white: the print dialog offers nothing else, and a job that asks for
  colour anyway is sent to the printer as monochrome and counted and priced that way.
- **Two-sided.** `--sides default-two-sided` makes two-sided what people get unless they choose
  one side. `--sides force-two-sided` offers nothing else, and a job that asks for one side is
  printed on two. Both need the queue to offer two-sided, so setting one turns `--duplex` on; turning
  `--duplex off` under one is refused until the rule is `--sides any` again.
- **A longest job.** `--max-pages 50` refuses a job with more pages than that, copies included.
  The PC cancels it rather than sending it again, and the person's tray says why. A job whose
  pages can't be counted is let through.

Rules belong to a queue, not to people: to give students and staff different rules, make a queue
for each and let [groups](admin-ui.md) decide who may print to which.

### Queues that print straight away

A queue can print straight to one printer instead of holding its jobs:
`tapqueue-admin queues edit office-direct --direct office` (`--direct none` to hold again), or
**Jobs** in the queue's Edit dialog. It's for the printer in a locked office that nobody needs to
tap at, while its printing is still matched to a person, counted against their page limit,
[charged](accounting.md) and in the reports.

The job is released the moment it has arrived, as if its owner had done it. If it can't print
there (the printer is down, they're over their limit, they can't pay), it stays held like any
other job, their tray says why, and they can release it at another printer.

Until a printer has answered, a queue offers what TapQueue always did: Letter, Legal, Executive
and A4 at 600 dpi. Windows reads a printer's abilities when it adds it, so after adding or
changing printers choose **Refresh TapQueue** in the tray to see the difference on a PC.

TapQueue talks to printers over IPP only. A printer without IPP (raw port 9100 or LPD only) can't
be a TapQueue printer.

## Printer health

The server asks every printer for its status over IPP (Get-Printer-Attributes) when it starts
and every 30 seconds after that, and again whenever someone presses **Check now** or releases to
a printer last seen down. From the answer it works out:

| Health | Means | Releases |
|---|---|---|
| **ok** | Ready or printing, nothing reported | Go ahead |
| **warning** | Something to see to soon: toner or paper low, an unfamiliar status | Go ahead |
| **error** | A real problem: paper jam, out of paper, door open, a supply empty | Go ahead unless the printer has stopped |
| **offline** | Didn't answer | Held back |

A printer that has **stopped** (`printer-state` is stopped) or says it isn't accepting jobs
counts as unable to print. Releasing to it, from a station, the tray app or the console, refuses
straight away with the reason ("Office printer can't print right now (paper jam). Your jobs are
still held.") instead of sending jobs it won't print. Before refusing, the server checks the
printer once more in case it was just fixed.

Supply levels come from the printer's `marker-*` attributes (toner or ink name, colour, level
and its own "low" mark). Printers that don't report them just show no supplies.

Every change in a printer's problems (it goes offline, jams, runs low, is ready again) is
recorded in the activity log under **Printers**, logged by the server, and listed under
**Needs attention** on the console's Overview. `tapqueue-admin printers` shows the same.

## How a job is matched to a person

IPP jobs carry a username (`requesting-user-name`), but it's just a string the sending computer
fills in, and anyone can put anything there. TapQueue doesn't trust it on its own.

There are three ways the tray app can sign in, chosen under **Tray sign-in** on the console's
Directory page (`tapqueue-admin directory sign-in`):

| Tray sign-in | Who someone is | Needs |
|---|---|---|
| **Vouched for by the PC** (`workstation`) | The TapQueue user with the same name as the PC user, on the word of the PC's TapQueue service. Nothing to type. | An enrollment code, and clients 0.19 |
| **Name and password** (`domain`) | Whoever they sign in as in the tray: a domain account, or a local user's TapQueue password. Remembered on that PC. | AD for domain accounts |
| **By token** (`pc`, the default on servers set up before 0.19) | The username and token in the PC's `client.toml`. | A token per person per PC, or `auth.mode = "dev"` |

For anything bigger than a handful of PCs, use the first.

### Signed in by the PC

The TapQueue service on each PC runs as the system, holds the PC's key, and can ask the operating
system who is at the other end of a connection. So it can say who is signed in to the PC without
anyone typing anything:

1. A tray app starts and asks the service on its own PC to sign it in.
2. The service asks the operating system which PC user that is, and tells the server, with the
   PC's key: sign in PC user `CORP\jake` on this PC.
3. The server signs in the TapQueue user of that name (`CORP\jake`, `jake` and `jake@corp.local`
   all count as `jake`) and hands the session back through the service.

And because the PC is trusted to say who its users are, **a job is its PC user's whether or not
their tray app is running**: a job through the PC's own printer, printed by `jake`, is jake's. A
lab or kiosk PC with only the service installed still prints to the right person's queue.

What that trust means:

- **It needs an enrollment code** (below, under Security notes). Without one, any machine that
  can reach the server could register as a PC and say it's anyone. The console refuses to turn
  this on without a code, and refuses to turn the code off while it's on.
- **Whoever is an administrator on an enrolled PC can sign in as anyone**, by reading the PC's key
  or making a local account with someone's name. They could see, release and delete that
  person's held jobs. That's the same trust a domain puts in its PCs; don't enroll PCs whose
  administrators you wouldn't trust with that. Check **Workstations** for PCs you don't know.
- Someone whose PC user isn't a TapQueue user is told so by the tray ("isn't set up to print with
  TapQueue"), and their jobs are refused. Sync them from [AD](active-directory.md) or
  [Entra ID](single-sign-on.md#entra-id-sync), or add them.

### By PC and PC user (clients 0.8 and later)

With the other two ways of signing in, the tray app signs in by itself and the PC's service
vouches for it afterwards:

1. **The PC gets a key.** The first time the TapQueue service on a PC checks in, the server gives
   that PC a key. The service keeps it in `workstation-key.json` (in `%ProgramData%\TapQueue` on
   Windows, `/var/lib/tapqueue-client` on Linux), readable only by SYSTEM and administrators, or
   root. From then on the server only accepts check-ins for that computer name with that key.
2. **Its printers carry a print key.** The service adds the PC's printers with a path like
   `/ipp/secure/pc/<print key>`. The print key is made from the PC's key but can't be turned back
   into it, so although anyone on the PC can read a printer's path, it only tells the server which
   PC a job came from, whatever address the job arrives from.
3. **The service vouches for each tray app.** When someone's tray app signs in, it asks the
   service on the same PC (over the local pipe or socket it already uses for "Check for updates")
   to vouch for its session. The service asks the operating system which PC user is on the other
   end (Windows tells it the account behind the pipe; Linux the user behind the socket), and tells
   the server, with the PC's key: this session belongs to PC user `CORP\jake` on this PC. The tray
   app's own word for who it runs as isn't used.
4. **A job goes to the session of the PC user who printed it.** Windows' spooler and CUPS fill in
   the job's username with the PC user who printed. The server looks among the sessions this PC
   vouched for and gives the job to the one whose PC user matches (`CORP\jake`, `jake` and
   `jake@corp.local` all count as `jake`).

| Signed-in sessions this PC vouched for | Result |
|---|---|
| one for the PC user who printed | The job is theirs. |
| none for that PC user (even if someone else is signed in there) | The job is refused; the PC shows a print error telling them to sign in to TapQueue. |
| the job has no username at all | It goes to the one person signed in there, if there's exactly one. |

This works the same on a terminal server with dozens of people, on PCs behind NAT or a VPN, and
on PCs whose address changes: neither the address nor the username alone decides anything.

### By address (keyless jobs)

Printers that clients older than 0.8 added, and jobs sent straight to the server, have no print
key. While **Jobs without a PC key** (Server page, or `tapqueue-admin server set address-matching`)
is on, the default, they're matched the old way: the server finds the signed-in session(s) at the
**IP address the job came from**:

| Signed-in users at that address | Result |
|---|---|
| exactly one | The job is theirs. |
| several (e.g. a terminal server) | The one whose Windows username matches the job's username. |
| none | With `auth.mode = "dev"` only, the job's username is trusted. Otherwise the job is refused. |

That breaks down behind NAT (many PCs share an address), on terminal servers (matching falls back
to a username the tray app reports itself) and when someone sets `requesting-user-name` by hand.
Once every PC under **Workstations** shows a key, turn address matching off: keyless jobs are then
refused.

### Moving over

Nothing to do but update. A PC's service gets its key at its first check-in on client 0.8 with a
0.8 server, re-adds its printers with the print key (once, like **Refresh TapQueue**), and tray
apps are vouched for at their next sign-in or heartbeat. Jobs already held keep their owner.

- A PC that was **reinstalled** loses its key, and its service is then turned away ("already has a
  TapQueue key"). Forget it under **Workstations** (or `tapqueue-admin workstations forget`); it
  gets a new key at its next check-in. Forgetting a PC also stops its old printers' jobs from being
  accepted until the service has re-added them.
- Going back to a client older than 0.8 on a PC that has a key needs the same: forget the PC.

### Limits

- **The tray app isn't running** (not started, crashed, not installed): that PC user's jobs have no
  owner. Not so when people are [signed in by the PC](#signed-in-by-the-pc).
- **Anyone on a PC can print into another signed-in PC user's queue there**, by sending a job
  straight to the server with that PC's print key (readable from the printer) and the other
  person's username. They can't release or read anyone else's jobs, and can't do it from another PC.
- Over plain HTTP, keys and print keys cross the network in the clear like everything else: point
  clients at `https://` and turn `tls.require` on ([tls.md](tls.md)).

A job that can't be matched to anyone is refused rather than stored (the PC shows a print error
asking the person to sign in to TapQueue), and the activity log notes it. The logic
lives in [`JobOwnerResolver`](../src/TapQueue.Server/Jobs/JobOwnerResolver.cs), the only place that
decides ownership.

## Security notes

- Clients, stations and the admin console reach the server over TLS (`https://` and `ipps://` on
  port 8632), with a self-signed certificate they pin the first time they connect, or your own;
  see [TLS](tls.md). Plain HTTP on port 8631 still works until `tls.require` is on, and anything
  sent that way, tokens and documents included, crosses the network in the clear.
- Any machine that can reach the server can register itself as a PC (a workstation) unless you
  ask for an enrollment code: `sudo tapqueue-admin server enrollment-code new` (or **Server** in the
  console) makes one, shown once. From then on a PC without a key only gets in with the code:
  `enrollment_code` in its `client.toml`, `/ENROLL=<code>` for the Windows installer, or
  `TAPQUEUE_ENROLLMENT_CODE` for `install.sh` and `install.ps1`. PCs that already have a key carry
  on as they are. Every user of a PC can read its `client.toml`, so the code keeps strangers'
  machines out, not your own users; send it over `https://`. `server enrollment-code off` stops asking.
- Releasing to a printer uses whatever its `uri` says: `ipps://` encrypts it, and
  `--tls-skip-verify` accepts the printer's own self-signed certificate.
- Tokens (user, station, session) are long random values, stored as SHA-256 hashes. Badge numbers
  are short, so a plain hash of one could be found by trying every number; they're stored as an
  HMAC-SHA-256 made with a key that isn't in the database (`/var/lib/tapqueue/secrets/badge.key`,
  made on first start, readable only by the `tapqueue` user), with only the last four characters
  kept so admins can tell badges apart. Someone who gets the database, or a copy of it, without
  that key learns nothing about the cards. Someone who gets the whole data directory, or an
  unencrypted backup (the key is in backups, or cards couldn't be matched after a restore), can
  still work the numbers out: encrypt backups ([backup.md](backup.md)). Cards stored by servers
  before 0.16 are converted when 0.16 first starts.
- A new server has no admin. The console creates the first one for whoever has the **setup code**,
  which the server makes when it starts, writes to its log, and shows with
  `sudo tapqueue-admin server setup-code`. It stops working once someone can sign in as a full
  admin ([admin-roles.md](admin-roles.md#setting-up-a-new-server)).
- PCs and stations install new builds from the server by themselves, as SYSTEM or root. A release's
  list of programs is **signed** where it's built, with a key no server has, and each PC and
  station checks that signature itself; a build without one is checked against the release on
  GitHub instead. Either way a server that was taken over can pass on TapQueue's releases, and
  nothing else ([releasing.md](releasing.md#signed-releases)).
- People sign in to the [web page](web-page.md) and the console with a cookie that's HTTP-only and
  `SameSite=Strict`, and a change made with it needs a header another site can't send.
  [Single sign-on](single-sign-on.md) checks the provider's signature on every sign-in and takes
  someone for a TapQueue user by name only inside the domain you set.
- Wrong passwords are counted for each name from each address: after 5 (changeable), sign-in as
  that name is refused from that address for 15 minutes, and an address that gets 20 wrong over
  any names is refused altogether. It isn't per name alone, or anyone on the network could keep
  an admin out of the console by guessing at their name.
- Behind a reverse proxy, every connection comes from the proxy. List it in
  `server.trusted_proxies` ([install-server.md](install-server.md#behind-a-reverse-proxy)) and the
  server takes each caller's address from `X-Forwarded-For`; without that, don't put a proxy in
  front: everyone would share one address, so one person's wrong passwords would lock everybody
  out, and jobs matched by address would go to the wrong people.
- Held documents live in `/var/lib/tapqueue/spool`, readable only by the `tapqueue` user.
- A job's pages are counted from the document itself, and for a PDF that means the page count
  the file states. Someone who edits their PDFs by hand can make a long job count as a short one,
  so page limits and reports are for accounting among your own users, not a defence against one
  who sets out to cheat. The printer's own page counter is the check on that.
- One job can be at most 512 MB, and one person can have at most 2048 MB of documents waiting
  (`tapqueue-admin server set held-limit <megabytes>`, or **Server → Settings**; 0 for no limit), so
  someone who may print can't fill the server's disk with held jobs. A job that would go past it
  is refused, and the PC shows why. Size the disk for the people who print at once.
- Card numbers from cheap 125 kHz and MIFARE readers are easy to copy. A tap means "this person is
  standing at the printer", nothing stronger.
- `auth.mode = "dev"` lets anyone sign in as anyone. It's for testing.
