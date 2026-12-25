# Changelog: server and station

All notable changes to the TapQueue server, release station and `tapqueue-admin` are recorded
here; they share a version and are released together with tags `server-vX.Y.Z`. The Windows and
Linux clients have their own version and [changelog](CHANGELOG-client.md). Up to 0.1.0 everything shared one version.

The format follows
[Keep a Changelog](https://keepachangelog.com/en/1.1.0/) and versions follow
[Semantic Versioning](https://semver.org/). Until 1.0, a minor version bump (0.x.0) can contain
breaking changes; they're listed under **Changed** with what to do.

## [Unreleased]

## [0.20.1] - 2026-12-25

### Changed
- Updated the libraries TapQueue is built with (SQLite, directory sign-in and configuration files) to
  their current versions. Nothing works differently.

## [0.20.0] - 2026-12-02

### Added
- `tapqueue-admin groups` lists the groups, where each comes from (TapQueue or the directory), its
  members and what it may use. `tapqueue-admin users` shows where each person comes from and who
  is disabled, and why.

### Changed
- A notice that a job was refused as it was printed says which queue and job, so the Windows tray
  (clients from 0.20) can take its failed copy out of the person's print queue.
- `tapqueue-admin sso`, run on the server, suggests the redirect URI by the server's own name over
  HTTPS instead of `localhost`, which no browser elsewhere can use.

### Fixed
- **A job refused for its length printed over and over.** A job longer than its queue's
  `--max-pages`, one too big, or one that took its owner past the space one person may have
  waiting was refused in a way the Linux client (CUPS) answers by sending the whole job again at
  once, for ever: hundreds of times a minute, each one a line in the activity log and a
  notification on the person's tray. It's now canceled on the PC, the person is told once, and
  someone over the held-space limit is told too.
- **A two-sided rule on a queue that didn't offer two-sided did nothing.** `--sides
  default-two-sided` or `force-two-sided` was accepted on a queue with `--duplex off` and then
  quietly ignored. Setting one now turns two-sided on for the queue, and turning two-sided off under
  one is refused. A queue saved like that by 0.19 still needs `queues edit <id> --duplex on`.
- Single sign-on as someone who is a TapQueue account of its own (not from the directory, where
  one is connected) said they weren't set up in TapQueue. It now says to sign in with their
  TapQueue password.
- A card nobody owns, tapped where people may link their own badge, now tells them how (**Link my
  badge** in TapQueue on their PC or the web page) instead of to ask an admin.
- `tapqueue-admin users password` no longer calls it an admin console password: it's the
  person's password for the web page and the tray too.

## [0.19.0] - 2026-11-16

### Added
- **Signed in by the PC, with nothing to type.** A third way for the tray to sign in
  (`tapqueue-admin directory sign-in workstation`, or **Tray sign-in** in the console): the
  TapQueue service on each PC tells the server who is signed in to it, and that PC user is the
  TapQueue user of the same name. No tokens to hand out and no passwords to type, it works for
  users synced from a directory, and a job is its PC user's even when their tray app isn't
  running, so a PC with only the service on it still prints to the right person. It needs an
  enrollment code, since every enrolled PC is trusted to say who its users are, and clients 0.19.
  `POST /api/v1/client/workstation-sign-in`. See
  [docs/how-it-works.md](docs/how-it-works.md#signed-in-by-the-pc).
- **Local users sign in to the tray with their password.** "Name and password" tray sign-in
  (`domain`) used to be for Active Directory accounts only; a local user's TapQueue password now
  works too, with or without AD.
- **A new server is set up in the console.** A server nobody can sign in to yet shows "Set up
  this server" and creates the first full admin for whoever has the setup code, which
  `install-server.sh` prints (`tapqueue-admin server setup-code`, and the server's log). Setting
  up no longer means running in dev mode with the console open to the network.
- **Cost accounting and balances.** A price per page in black and white and in colour, with a
  discount for two-sided, for the server and for each printer; each job's cost worked out when
  it's released, and in reports and their CSV; and, if you choose, balances people pay from, with
  top-ups, a history of every change, people who may print without one, money back for pages that
  didn't print, and an amount for a whole group at once. Off by default. The console's
  **Balances** page, `tapqueue-admin accounting`, `balances`, `users balance` and
  `groups balance`. Database schema 22. See [docs/accounting.md](docs/accounting.md).
- **A web page for people's own jobs**, at `/my`: from any browser or phone, people sign in with
  their password (or single sign-on) to see, release and delete their jobs, see their balance and
  page limit, and link a badge. No tray app needed. `server set user-portal off` turns it off.
  Database schema 24. See [docs/web-page.md](docs/web-page.md).
- **People link their own badge.** In the tray or on the web page they choose the printer they're
  standing at and tap; a card nobody owns becomes theirs. One person at a time per station, up to
  five cards each, and a card that's already someone's is never taken.
  `server set badge-self-enroll off` leaves cards to admins.
- **Queue rules.** A queue can print two-sided by default or always (`--sides`), and refuse jobs
  over a number of pages (`--max-pages`); the PC shows why, and so does the person's tray.
  Database schema 23.
- **Queues that print straight away.** `queues edit <id> --direct <printer-id>` makes a queue
  print to one printer without holding its jobs, while they're still matched to a person,
  counted, limited and charged. A job that can't print there stays held and its owner is told.
- **Single sign-on** for the console and the web page, with any OpenID Connect provider (Entra
  ID, Google, Okta, Keycloak…). **Admins → Single sign-on**, or `tapqueue-admin sso`. See
  [docs/single-sign-on.md](docs/single-sign-on.md).
- **Entra ID sync.** The directory sync can read Microsoft Entra ID through Microsoft Graph
  instead of Active Directory: groups (with nested groups) and single users, disabled accounts,
  and cards from a user property.
- **Signed releases.** A release's list of programs can be signed where it's built
  (`scripts/new-release-key.sh`, `scripts/sign-release.sh`). The server keeps the list and its
  signature with the builds it hands out, and PCs and stations from 0.19 check them themselves,
  so they update without reaching GitHub. The Updates page shows which builds are signed.
  Database schema 21. See [docs/releasing.md](docs/releasing.md#signed-releases).
- **Station screens and taps say what a job cost** and what's left, where printing is paid for.
- `GET /api/v1/me/quota`, `/me/account`, `/me/badges` and `/me/badge-enrollment` for the tray and
  the web page.

### Changed
- **A queue that doesn't offer colour prints in black and white, always.** It used to only not
  offer colour in the print dialog; a job that asked for colour anyway was passed on as it was.
  Such a job is now sent to the printer as monochrome, and counted and priced that way. Turn
  **Offer color** on for queues whose printers should print colour.
- **A People admin can set people's passwords**, since they're now for the web page and the tray
  too. Setting the password of someone with an admin role still takes a full admin.
- **The console's "Active Directory" page is "Directory"**, for either kind.
- A station's tap can answer `enrolled` (a card was just linked) besides the outcomes before.
- The test suite runs on Windows as well as Linux.

## [0.18.0] - 2026-10-12

### Added
- **Startup settings in the console.** The settings that could only be changed by editing
  `server.toml` on the server can now be changed by a full admin on the **Server** page: client
  sign-in (`auth.mode`), HTTPS and IPPS (`tls.listen`, `tls.require`, the certificate files and
  names), discovery, reverse proxies, and where backups are copied and their passphrase. A change
  is checked first (a certificate file is loaded, a new port tried, and switching to tokens is
  refused while nobody could sign in to the console), kept in the database, and used from the
  next restart, which the page offers; until then it shows both what's running and what's saved.
  What's saved there wins over `server.toml`; a setting nobody changed keeps following the file.
  `server.listen`, `server.data_dir` and `admin.token` stay in the file only. If a saved setting
  keeps the server from starting, `tapqueue-server --forget-console-settings` goes back to the
  file. `GET` and `PATCH /api/v1/admin/server/startup`. See
  [docs/install-server.md](docs/install-server.md#changing-them-in-the-console).

## [0.17.0] - 2026-10-12

### Added
- **Released jobs are followed at the printer.** "Released" used to mean the printer accepted the
  job; what happened to it afterwards was never looked at, and the document was already gone. Now
  the server asks the printer about each job until it's finished and keeps the document that
  long. A job the printer aborts is held again, counts against no page limit, and can be released
  at another printer. A job stopped at the printer's panel gives back the pages that didn't print
  when the printer says how many did. The console, `tapqueue-admin jobs` and the API's `printState`
  say **printing**, **printed** or **stopped**, and `printedPages` is the printer's own count
  where it gives one. Printers that can't be asked about a job behave as before. Database schema 19.
- **Queues offer what the printers can do.** A queue used to tell every PC the same thing: four
  paper sizes, 600 dpi, one tray, no finishing, whatever the printers behind it were. It now
  offers the paper sizes, trays, paper types, finishing and resolutions the printers report, the
  document formats every printer takes, and colour and two-sided only if some printer can do them
  (and the queue's settings allow). A job that asks for a paper size is released only at a printer
  that has it; elsewhere the release is refused with the reason and the job stays held. A colour or
  two-sided job released at a printer that can't prints in black and white or on one side, the
  release result says so (`note`), and the job is recorded as it came out. See
  [docs/how-it-works.md](docs/how-it-works.md#what-a-queue-offers).
- **A screen at the station.** A tap that found nothing waiting, one that was refused (over a
  page limit, a printer that can't print, not allowed there) and a card nobody has all looked the
  same at the printer: nothing happened. Each station now has a screen page that any browser
  next to the reader can show, on a tablet, an old phone or a monitor: green with a tick for
  printing, amber for nothing waiting, red with the reason for a refusal or an unknown card, and
  between taps whether the printer is ready. **Screen link** on a station in the console, or
  `tapqueue-admin stations screen <id>`, makes its address. The station program isn't involved,
  so it works with stations on any version. Database schema 20. See
  [docs/release-station.md](docs/release-station.md#a-screen-at-the-station).
- **A tap that printed nothing is explained on the person's PC.** With a 0.17 client, the tray
  says "You tapped at Office printer, but nothing was waiting to print", or why a release was
  refused, or that a printer gave up on a job and it's waiting again (`GET /api/v1/me/notices`).
- **Downgrade.** The Server page has a Downgrade section (`tapqueue-admin server downgrade`) that
  takes the whole site back to an older release when an update turned out badly: it hands out that
  release's clients and station build, then installs that release of the server. The running
  server steps its database back first, after making a backup. 0.17.0 is the oldest release that
  can be gone back to. See [docs/install-server.md](docs/install-server.md#downgrading).

### Changed
- **Client and station builds only come from GitHub releases.** Uploading a build is gone: the
  upload forms on the Updates page, `tapqueue-admin clients publish`, and `POST` to
  `/api/v1/admin/client-builds` and `/station-builds`. Nobody with access to the console can hand
  PCs and stations a program of their own any more. Use **Check for updates** (or
  `tapqueue-admin clients update` and `stations update`), which needs the server to reach GitHub.
- **Stations check an update against GitHub before installing it.** A station used to install
  whatever build its server handed out. It now fetches the release's list of programs
  (`SHA256SUMS.programs`) from GitHub itself and installs the build only if it's on it, so a
  server that was taken over can't run a program of its own on the stations. Stations need to
  reach `github.com` to update. `releases_url` in `station.toml` is for sites that build their own.
- **The clients share this version number** from now on (see the clients' changelog).

## [0.16.0] - 2026-10-12

### Added
- **A tap no longer holds up the next person.** A release station used to wait for the whole
  release (up to 2 minutes of retrying a busy printer, 5 minutes to send each job) before it read
  another card. Now the server answers a tap after at most 5 seconds and carries on sending by
  itself, and the station reads cards while earlier taps are still being answered. What came of a
  slow release is in the activity log; a job the printer refuses is held again. The wait, how long
  a busy printer is retried and how long one job may take to send are settings (`tap-wait`,
  `printer-busy`, `printer-send`).
- **Job history and the activity log are kept as long as you choose.** `job-history` deletes
  finished jobs (document names, owners, source PCs) after a number of days; the default is still
  for ever. `activity-log` replaces the fixed 90 days. Reports reach back only as far as job
  history is kept.
- **Colour and two-sided printing are recorded for each job** and added up in reports, the CSV
  and `tapqueue-admin report`, from the print dialog's choices or what a raster document says. A
  job that left colour to the printer counts as neither; so do jobs from before this version.
- **A time zone setting** (`time-zone`, e.g. `Europe/Oslo`) for where days start: page limit
  periods, reports, and the times of the daily backup and directory sync. Until now it was the
  server machine's, so a server on UTC reset "daily" limits at UTC midnight. The default is
  still the machine's.
- **Reverse proxies**: `server.trusted_proxies` in `server.toml` lists proxies whose
  `X-Forwarded-For` and `X-Forwarded-Proto` are believed, so callers behind one are told apart.
  See [docs/install-server.md](docs/install-server.md#behind-a-reverse-proxy).
- **Encrypted backups, and backups off the server's disk.** `backup.passphrase` in `server.toml`
  encrypts every new backup (AES-256-GCM); `backup.copy_to` copies each one to a second folder,
  such as a mounted network share, and keeps that folder in step with what the server keeps.
  `tapqueue-server --restore` decrypts with the passphrase from `server.toml` or
  `--passphrase-file`. See [docs/backup.md](docs/backup.md).
- All of the settings above are on the console's Server page and in `tapqueue-admin server set`.

### Changed
- **Sign-in lockout is per name and address**, not per name. Five wrong passwords for a name used
  to lock that name for everyone, so anyone on the network could keep an admin out of the console.
  Now they lock that name from that address only, and an address that gets 20 wrong over any
  names is refused altogether. The number of tries and the minutes are settings
  (`sign-in-attempts`, `sign-in-lockout`).
- **Card numbers are hashed with a secret key** (HMAC-SHA-256) instead of plain SHA-256, which
  for numbers that short could be reversed by trying them all. The key is made on first start in
  `data_dir/secrets/badge.key` and is included in backups. Stored cards are converted when this
  version first starts; nobody has to tap again. **Going back to 0.15 after that needs the
  `upgrade` backup made at that start** (as any downgrade does): 0.15 can't read the new hashes.
  If you copy the database to another machine by hand, copy `secrets/` with it.
- Backups now hold `secrets/` as well, and the daily backup's time is in the time zone setting.
- A release station that taps while the server is busy with an earlier tap may get the new
  outcome `releasing` ("your jobs are on their way") instead of `released`.

## [0.15.0] - 2026-10-12

### Added
- **Email notifications.** The server emails the people you list when a printer is unreachable or
  stops (paper jam, out of paper), when a release station stops checking in, and when a PC's
  client crashes, and again when a printer or station recovers. Low toner and other warnings can
  be added. The emails go out through your own mail server or provider: enter its SMTP settings
  on the console's new **Notifications** page (STARTTLS, TLS, or neither for a local relay), send
  a test email, and turn them on. A printer or station has to stay wrong for 5 minutes first
  (changeable), a PC that keeps crashing sends at most one email an hour, and an email that can't
  be sent is tried again for a day. `tapqueue-admin notifications` shows the settings, sends a
  test and turns them on or off. See [docs/notifications.md](docs/notifications.md).

## [0.14.0] - 2026-10-12

### Added
- People can delete a job they've already released, not only a held one (from the tray app's
  **My print queue**, client 0.10 on). The server asks the printer to stop it and gives back the
  pages that didn't print: all of them if the printer hadn't started, the rest if it was part way
  and says how many it printed. A printer that had started and doesn't say gives nothing back.
  Page limits and reports count what's left, and the job's page in the console shows what was
  given back. Only jobs released from this version on can be stopped: the server has to have kept
  the printer's number for the job.
- `GET /api/v1/queues` for the tray app: the queues the signed-in person may print to, as they
  are now rather than when they signed in.

### Changed
- Deleting your own job (`DELETE /api/v1/me/jobs/<id>`) now answers 200 with what happened
  instead of an empty 204. Older tray apps don't mind.
- The database moves to schema 17 (a backup is made first, as always).

## [0.13.0] - 2026-10-12

### Added
- **Check for updates** for clients and stations, on the console's Updates page. It asks GitHub
  for the newest client release, or the station build that goes with this server (never a newer
  one), and **Publish** has the server download it, check it against the release's `SHA256SUMS`
  and hand it out, so PCs and stations update without anyone downloading and uploading programs.
  `tapqueue-admin clients update` and `tapqueue-admin stations update` do the same; `--check` only
  looks. Needs the server to reach `api.github.com` and `github.com`, and the same role as
  publishing a build by upload (admin of Updates). Uploading a build still works.

## [0.12.1] - 2026-10-11

### Added
- A limit on how much one person can have waiting to print: 2048 MB of held documents unless
  changed with `tapqueue-admin server set held-limit <megabytes>` or under **Server → Settings**
  (0 for no limit). Before, anyone who may print could fill the server's disk with held jobs. A
  job that would go past the limit is refused with a message to release or delete some first.

## [0.12.0] - 2026-10-11

### Added
- Reports: pages printed over any period, added up by person, group, printer, queue, day or
  month. **Reports** in the console (for anyone with a role in Jobs) with a CSV download,
  `tapqueue-admin report [--by ...] [--from ...] [--to ...] [--csv]`, and
  `GET /api/v1/admin/reports/usage`. They count what page limits count: released jobs, pages times
  copies. See [docs/reports.md](docs/reports.md).

### Changed
- The database goes to schema 16 (an index for reports). The server backs it up first, as it
  does before every schema change since 0.11.

## [0.11.0] - 2026-10-11

### Added
- Backups. The server backs up its database, TLS certificate and Active Directory CA into
  `data_dir/backups` every day at 02:00 (the newest 7 are kept) and before an upgrade changes the
  database. `tapqueue-admin backups` and **Server → Backups** in the console list them, make one
  now, download and delete them and change the schedule; full admins only, since a backup holds
  every hashed password and the server's private key. Restore one with the server stopped:
  `sudo -u tapqueue /opt/tapqueue/tapqueue-server --restore <file>`, which moves what was there
  aside instead of deleting it. Held documents and published builds aren't in a backup, and the
  backups are on the server's own disk: copy them off with `tapqueue-admin backups download latest`.
  See [docs/backup.md](docs/backup.md).

## [0.10.0] - 2026-10-11

### Changed
- Each queue needs its own name (whatever the case), at most 127 characters and without tabs or
  line breaks. PCs know their printers by name, so two queues with one name could never both be
  added. If you already have two with the same name, rename one.

### Fixed
- Crash reports and rejected tray sign-ins, which need no sign-in to send, each added a line to
  the activity log, so anyone who could reach the server could bury it and fill the disk. The log
  now takes at most five of each a minute from one address; crash reports themselves are still kept.
- Job and user names longer than the 255 characters IPP allows are cut to that instead of being
  stored and logged whole.
- PDFs are counted one at a time, so several large ones arriving together can't use up the
  server's memory.
- An admin console sign-in as a local user who has no console password took less time to refuse
  than a wrong password, which told a guesser which users have one.
- Station: an answer that isn't the server's (a proxy's error page, say) no longer ends its
  heartbeats until the next restart, or stops the station on a tap.

## [0.9.5] - 2026-10-09

### Added
- Enrollment code for PCs. `tapqueue-admin server enrollment-code new` (or **Server** in the
  console) makes a code, shown once; from then on a PC without a key only registers with it
  (`enrollment_code` in `client.toml`, client 0.9.5 and later). PCs that already have a key aren't
  affected. Off by default, so any PC that can reach the server can still register until you turn
  it on. See [Security notes](docs/how-it-works.md#security-notes).

### Changed
- A job that can't be matched to anyone (nobody is signed in to TapQueue where it came from) is
  refused instead of being held with no owner. The PC shows a print error asking the person to sign
  in to TapQueue and print again. Nobody could release such a job, and anyone who could reach the
  server could fill its disk with them. The activity log notes refusals, once a minute per source.

### Fixed
- Two releases for one person at the same moment (a tap at two stations, or a tap and the tray app)
  could together print past their page limit. Releases now take turns per person.

## [0.9.0] - 2026-10-08

### Added
- Enrolling a card by tapping it can be tied to one station. The console's **Enroll card** dialog
  has a **Station** choice (remembered per browser) when there's more than one, and only a card
  tapped there is picked up; `tapqueue-admin badges add <user> --last-tap --station <id>` and
  `badges unknown --station <id>` do the same. Before, the newest unknown card tapped anywhere
  was used, which with several readers could be someone else's. The server keeps the last 20
  unknown taps of each station (it was 20 in all), so a busy reader can't push out another's.

### Changed
- Only operators and admins of People see cards nobody owns (`GET /api/v1/admin/badges/unknown`);
  viewers no longer do. Those are whole card numbers, unlike enrolled cards, which are stored hashed.
- Only a full admin can change the Active Directory domain controller, its CA certificate, or the
  bind account and its password. Admins of the Active Directory area still change everything else.

### Security
- An admin of only the Active Directory area could point TapQueue at a domain controller of their
  own and sign in to the console as any Active Directory admin. Changing where the directory is
  read from now takes a full admin.
- Card numbers longer than 128 characters are refused, and what a PC's check-in or sign-in says
  about itself (version, computer and user names) is cut to a sane length, so whoever can reach
  the server can't fill its database with them.
- A job sent in several Send-Document requests is canceled once it passes 512 MB, the limit that
  already applied to a job sent in one request.
- Release stations write only the last four characters of an unknown card to their log.

### Fixed
- A malformed nameWithLanguage or textWithLanguage value in an IPP request was answered with a
  server error instead of being read as empty.
- A damaged stored console password hash is treated as a wrong password rather than an error.
- `POST /api/v1/admin/release` and `/users/bulk` answer 404 or do nothing for a missing username
  list instead of failing.

## [0.8.0] - 2026-10-08

### Added
- TLS. The server also listens on port 8632 (`tls.listen`) for HTTPS and IPPS: the client API,
  stations, the admin console and printing, encrypted. It makes itself a self-signed certificate
  on first start (in `data_dir/tls`), or uses yours from `tls.cert_file` and `tls.key_file`,
  picking up renewed files without a restart. `tls.require` refuses plain HTTP from other
  machines once everything has moved over. `tapqueue-admin server` shows the certificate and its
  SHA-256 fingerprint. Stations trust a self-signed certificate the first time they connect, or
  the one `server_cert_fingerprint` in `station.toml` names; `tapqueue-admin` takes `--fingerprint`.
  Queues are advertised as `ipps://` over TLS, and the installers' server search offers the
  `https://` address. See [tls.md](docs/tls.md).
- Per-job identity instead of IP-based ownership. Each PC's TapQueue service (client 0.8) gets a key,
  and its printers carry a print key made from it, so the server knows which PC a job came from
  whatever its address. The service vouches for which PC user runs each signed-in tray app, and a
  job goes to the session of the PC user who printed it, also on terminal servers and behind NAT.
  Workstations show whether each PC has a key, and clients whether their PC vouched for them. See
  [how-it-works.md](docs/how-it-works.md#how-a-job-is-matched-to-a-person).
- **Jobs without a PC key** setting (Server page, `tapqueue-admin server set address-matching on|off`):
  whether jobs from older clients are still matched by address. On by default; turn it off once
  every PC has a key.
- **Check for updates** on the console's Server page. It asks GitHub for the newest server release
  and, if it's newer, updates now or at a time you pick (you can call a scheduled update off). The
  download is checked against the release's SHA256SUMS before anything is installed.
  `install-server.sh` now also installs `tapqueue-update.path` and `tapqueue-update.service`, which
  do the upgrade as root; servers installed before this release need one upgrade by hand first.
  See [Upgrading](docs/install-server.md#upgrading).

### Changed
- The server listens on a second port, 8632, by default. Open it in the firewall
  (`sudo ufw allow 8632/tcp`), or set `tls.listen = ""` to keep TLS off. Plain HTTP on 8631 is
  unchanged.
- Once a PC has a key, check-ins for its computer name need that key. A reinstalled PC is turned
  away until it's forgotten under Workstations, which gives it a new key. Database schema 15.

### Fixed
- A domain sign-in at the same moment as the Active Directory sync could fail its LDAPS check:
  each connection rewrote the trusted CA file the other was reading. It's now only written when
  the CA certificate changes.
- Jobs being sent to a printer when the server stopped (a restart from the console, an update)
  are held again when it starts, instead of staying "releasing" for good.

### Security
- With HTTPS on, opening the admin console over plain HTTP from another machine moves the browser
  to HTTPS, and the console tells browsers to keep using HTTPS, so admin passwords and sign-in
  cookies don't cross the network unencrypted. On the server itself, http://localhost still works.
- Print jobs can no longer take the server down: the IPP attributes in a request are limited to
  4 MB and collections to 16 levels deep, and counting a PDF's pages gives up on documents built to
  take forever or to unpack to gigabytes. Page counts over 100,000 count as 100,000.
- Request bodies are limited to 4 MB, except print jobs, client and station builds and user imports.
- Changing the Active Directory domain controller, its port or its CA certificate takes the bind
  account's password again, so the saved password can't be sent to another server.
- The admin console can't be shown in a frame on another site.
- A remembered tray sign-in with a domain account is forgotten after 30 days without use (a tray
  that stays signed in counts as using it), so a copied sign-in file doesn't work for ever.
- The sign-in throttle forgets names with no recent wrong passwords, so trying many names can't
  slowly use up the server's memory.
- In the user CSV export, a name that would start a spreadsheet formula (=, +, -, @) gets a
  leading `'`, so opening the file can't run it. Importing the file takes the `'` off again.
- Signing in to the tray with a domain password is throttled like the console's sign-in: after
  5 wrong passwords for a name, or 20 from one address, within 15 minutes, wait 15 minutes.

## [0.7.0] - 2026-09-25

### Added
- Admin sign-in and roles. Admins are TapQueue users, local or from Active Directory. Give a
  person or a group the **viewer**, **operator** or **admin** role in an area of the console
  (Jobs, People, Active Directory, Fleet, Updates, Server) or in all of them. Admin in every area
  makes someone a full admin, who also manages admins. Local users sign in with a console password,
  AD users with their domain password. New **Admins** page, `tapqueue-admin admins` and
  `tapqueue-admin users password`, and the activity log now records which admin made each change.
  See [admin-roles.md](docs/admin-roles.md).

### Changed
- The admin console is available with `auth.mode = "token"` and asks for a sign-in; it shows each
  admin only the pages their roles cover. Dev mode still opens it to anyone, so you can give the
  first people roles; do that before switching to token mode. `admin.token` still gives
  `tapqueue-admin` full access. Database schema 14.

## [0.6.2] - 2026-09-24

### Fixed
- Changing **Tray sign-in** now takes effect on PCs that are already signed in: their sessions
  end and the tray signs in again the new way. Before, a tray signed in as the PC's user stayed
  signed in that way after switching to domain accounts, until it restarted.

## [0.6.1] - 2026-09-24

### Fixed
- Active Directory: a CA certificate set in the console is now trusted on servers whose LDAP
  library uses OpenSSL (Ubuntu 26.04), not only GnuTLS (Ubuntu 24.04). The server couldn't
  connect over LDAPS there ("Couldn't connect … over LDAPS").

## [0.6.0] - 2026-09-24

### Added
- Printer health monitoring. Printers are checked every 30 seconds (was every 2 minutes) for
  their state, what's wrong (paper jam, out of paper, door open…) and toner or ink levels. Each
  printer is ok, warning, error or offline; the console shows it with supply level bars and lists
  problems under Needs attention, `tapqueue-admin printers` shows it, and every change is
  recorded in the activity log (new **Printers** filter). See
  [how-it-works.md](docs/how-it-works.md#printer-health).
- Active Directory sync. Pick OUs, groups (members through nested groups too) and single users;
  TapQueue adds those people, keeps their names and enabled state in line with AD daily at a set
  time, and turns the picked groups into TapQueue groups whose permissions and page limits are
  set here. AD-disabled, expired and out-of-scope users are disabled, never deleted. Card numbers
  can come from an AD attribute. Every sync can be previewed first, and one that would disable
  too many users stops. LDAPS only. Console page **Active Directory**, `tapqueue-admin
  directory`, and [docs/active-directory.md](docs/active-directory.md).
- Tray sign-in with a domain account. A new Active Directory setting, **Tray sign-in**, has the
  tray app ask for an AD username and password (checked against AD over LDAPS) instead of signing
  in as the PC's user. The sign-in is remembered with a token, never the password, until the person
  signs out, an admin signs the PC out or the user is disabled. `tapqueue-admin directory sign-in
  <pc|domain>`. Needs client 0.6.0. See
  [active-directory.md](docs/active-directory.md#tray-sign-in).

### Changed
- Users and groups synced from AD can't be renamed, re-enabled, given or stripped of AD group
  members, or deleted in TapQueue (the API answers 409 with where to change it instead). Admins
  can still disable them and set their cards, limits and TapQueue groups. CSV import skips AD
  groups in the groups column.
- Releasing to a printer that is unreachable, stopped or not accepting jobs is refused straight
  away with the reason, and the jobs stay held. The printer is checked again first, in case it
  was just fixed.
- A printer that answers Get-Printer-Attributes with an IPP error now counts as offline.

## [0.5.0] - 2026-09-24

### Added
- Linux clients. Client builds are published per platform (Windows or Linux) and each PC is
  offered its own platform's newest build; `tapqueue-admin clients publish` takes the Linux
  tarball too and tells the platform from the program. Workstations and client builds show their
  platform in the CLI and the console. Database schema 10 (applied on start).
- Crash reports from clients: the console shows them on Workstations (a PC with a recent crash
  shows as Crashed) and the Overview, and `tapqueue-admin crashes` lists and shows them. The
  newest 500 are kept. Database schema 11.

## [0.4.0] - 2026-09-24

### Added
- The server answers "is there a TapQueue server here?" broadcasts on UDP port 8631, so the
  Windows installer can find it. Set `server.discovery_port = 0` to turn this off.

## [0.3.0] - 2026-09-23

### Added
- Admin console at `http://<server>:8631/admin`: an overview of what needs attention, jobs
  (release or cancel any held job), users, cards (enroll one by tapping it at a station),
  printers, queues, stations, workstations, client updates and server status. It has no sign-in
  yet, so it's only served with `auth.mode = "dev"`. See [docs/admin-ui.md](docs/admin-ui.md).
- Admin API: `GET /server`, `GET /jobs/{id}` and `DELETE /jobs/{id}` (cancel a held job).
- Users can be renamed, disabled and deleted. A disabled user is signed out, can't sign in, has
  new jobs refused and can't release; their held jobs are kept. Deleting a user cancels their held
  jobs and removes their cards; job history keeps their name.
- Cards can have a label and be moved to another user.
- Activity log of admin changes, prints, releases, badge taps and sign-ins, kept for 90 days
  (`GET /api/v1/admin/events`), shown on the console's Activity page and in each user's,
  printer's and station's details.
- Groups decide which queues people may print to and which printers they may release at. Users
  in several groups get whatever any of them allows; users in no group may use everything.
  Jobs to a queue someone isn't allowed are refused, taps at a printer they aren't allowed say
  so, and clients are only offered what's allowed. Managed on the console's Groups page or
  `/api/v1/admin/groups`.
- Users: CSV import (previewed before anything changes), CSV export, and bulk disable, enable,
  delete and group changes.
- Stations send a heartbeat every 15 seconds, so the console shows whether each one is online,
  its version and whether its reader is working. Their settings (printer, reader, device, repeat
  time, minimum card length, name, location) can be changed from the server and apply without
  touching station.toml; a station can be restarted remotely or taken out of service with a
  message. See [docs/release-station.md](docs/release-station.md#managing-stations-from-the-server).
- Station updates: publish a `tapqueue-station` build on the server and every station installs
  it and restarts.
- Workstations: PCs whose TapQueue service checks in (client 0.3 and later) are listed with the
  client they run, whether their last update failed and who's signed in. An admin can tell a PC
  to update now, forget a PC, and sign a person out of a PC, after which jobs from it no longer
  go to them (`tapqueue-admin workstations`, `tapqueue-admin clients sign-out`).
- Hold hours and session timeout can be changed while the server runs, from the console's Server
  page or `tapqueue-admin server set`. server.toml still gives the defaults.
- The server's live log on the console's Server page (and `tapqueue-admin server log --follow`),
  and restarting the server from there when systemd runs it. The systemd unit treats exit code
  75 as a planned restart; reinstall it to pick that up.
- Page counts: each held job's pages are counted from its document (PDF, PWG raster, Apple
  raster, JPEG), taking page ranges into account, and shown in the console and `tapqueue-admin jobs`.
- Page limits (quotas) per day, week or month on users and groups, checked at release. A user's
  own limit overrides their groups'; otherwise the most generous group limit counts. The
  `quotaOverrun` setting chooses whether a job may take someone over their limit (default) or
  must fit in what's left. Console: Users, Groups and Server pages; CLI: `users quota`,
  `groups quota`, `quotas`, `server set quota-overrun`. See
  [docs/admin-cli.md](docs/admin-cli.md#page-limits). Database schema 9.

### Changed
- With `auth.mode = "dev"`, the admin API accepts requests without the admin token.
- The station systemd unit has a state directory and starts from a build installed there.
  Re-run `install-station.sh` to get it.

## [0.2.0] - 2026-09-23

### Changed
- Releases are tagged `server-vX.Y.Z`; the Windows client is released separately as `client-vX.Y.Z`.
- **Breaking:** queues and printers are stored in the database instead of `server.toml`, and are
  managed with `tapqueue-admin queues …` and `tapqueue-admin printers …`. Changes take effect
  without restarting the server. The server refuses to start while `server.toml` still has
  `[[queues]]` or `[[printers]]`. To upgrade, re-create them with the admin CLI, then delete those sections.
- The database schema is versioned, and upgrades are applied automatically at startup.

### Added
- One-command installs from GitHub:
  `curl -fsSL https://raw.githubusercontent.com/jthy10/TapQueue/main/install.sh | sudo bash -s server`
  (or `station`). Run it again to upgrade.
- `install-station.sh` in the station archive: asks for the server and station token, finds a
  pcProx or keyboard-style reader, and installs the service.
- Pushing Windows client updates: `tapqueue-admin clients publish TapQueue_client_X.Y.Z_win-x64.zip`
  makes every PC install that build within about a minute. `tapqueue-admin clients` shows which
  version each PC runs, and the log shows each PC downloading it.
  See [docs/windows-client.md](docs/windows-client.md#updates).
- Optional `tapqueue-console` service shows the server's live log on its own screen.
- The server logs one line per event.
- `tapqueue-admin printers add|edit|remove`, `queues`, `queues add|edit|remove`, `stations move`
  and `status`.
- Printers used by a release station can't be removed until the station is moved.
- `--version` on every program. The version, including the commit it was built from, also shows up
  in the server and station logs, `/healthz`, and the tray menu.
- Release archives (`TapQueue_server_X.Y.Z_linux-x64.tar.gz`, `TapQueue_station_…`), built by CI
  and attached to GitHub releases.
- `install-server.sh` in the server archive installs or upgrades the server in one step.
- `tapqueue-admin` run with `sudo` on the server reads the admin token from `/etc/tapqueue/server.toml`.
- Documentation split into `docs/`, including how jobs are matched to people and where that
  falls short (NAT, terminal servers).
- End-to-end tests for printing, holding, releasing and badge taps against a fake printer.

## [0.1.0] - 2026-09-23

First working version.

### Added
- IPP hold queue that Windows 11 prints to with its built-in driver; jobs are held per user.
- Release to a physical printer over IPP, keeping print options; retries while the printer is busy.
- Windows tray client configured by a file: signs in, adds the printer, shows and releases held jobs.
- `tapqueue-admin` for users, jobs, printers, badges and stations.
- `tapqueue-station`: release station for keyboard-style USB badge readers and RFIDeas pcProx
  readers. A tap releases the user's held jobs to the station's printer.
- Badge enrollment by an admin (`badges add --last-tap`).

[Unreleased]: https://github.com/jthy10/TapQueue/compare/server-v0.20.1...HEAD
[0.20.1]: https://github.com/jthy10/TapQueue/compare/server-v0.20.0...server-v0.20.1
[0.20.0]: https://github.com/jthy10/TapQueue/compare/server-v0.19.0...server-v0.20.0
[0.19.0]: https://github.com/jthy10/TapQueue/compare/server-v0.18.0...server-v0.19.0
[0.18.0]: https://github.com/jthy10/TapQueue/compare/server-v0.17.0...server-v0.18.0
[0.17.0]: https://github.com/jthy10/TapQueue/compare/server-v0.16.0...server-v0.17.0
[0.16.0]: https://github.com/jthy10/TapQueue/compare/server-v0.15.0...server-v0.16.0
[0.15.0]: https://github.com/jthy10/TapQueue/compare/server-v0.14.0...server-v0.15.0
[0.14.0]: https://github.com/jthy10/TapQueue/compare/server-v0.13.0...server-v0.14.0
[0.13.0]: https://github.com/jthy10/TapQueue/compare/server-v0.12.1...server-v0.13.0
[0.12.1]: https://github.com/jthy10/TapQueue/compare/server-v0.12.0...server-v0.12.1
[0.12.0]: https://github.com/jthy10/TapQueue/compare/server-v0.11.0...server-v0.12.0
[0.11.0]: https://github.com/jthy10/TapQueue/compare/server-v0.10.0...server-v0.11.0
[0.10.0]: https://github.com/jthy10/TapQueue/compare/server-v0.9.5...server-v0.10.0
[0.9.5]: https://github.com/jthy10/TapQueue/compare/server-v0.9.0...server-v0.9.5
[0.9.0]: https://github.com/jthy10/TapQueue/compare/server-v0.8.0...server-v0.9.0
[0.8.0]: https://github.com/jthy10/TapQueue/compare/server-v0.7.0...server-v0.8.0
[0.7.0]: https://github.com/jthy10/TapQueue/compare/server-v0.6.2...server-v0.7.0
[0.6.2]: https://github.com/jthy10/TapQueue/compare/server-v0.6.1...server-v0.6.2
[0.6.1]: https://github.com/jthy10/TapQueue/compare/server-v0.6.0...server-v0.6.1
[0.6.0]: https://github.com/jthy10/TapQueue/compare/server-v0.5.0...server-v0.6.0
[0.5.0]: https://github.com/jthy10/TapQueue/compare/server-v0.4.0...server-v0.5.0
[0.4.0]: https://github.com/jthy10/TapQueue/compare/server-v0.3.0...server-v0.4.0
[0.3.0]: https://github.com/jthy10/TapQueue/compare/server-v0.2.0...server-v0.3.0
[0.2.0]: https://github.com/jthy10/TapQueue/compare/v0.1.0...server-v0.2.0
[0.1.0]: https://github.com/jthy10/TapQueue/releases/tag/v0.1.0
