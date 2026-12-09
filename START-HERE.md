# Start here: run your own GodsWar server

This guide assumes no experience. Follow the steps in order; each one says what you need and how long it takes.
If a step fails, the error message says what to do, and `./setup.sh --help` lists every option.

```
 1. Choose where it runs ──► 2. Get the files ──► 3. Run setup.sh ──► 4. Log in as admin
                                                                          │
              6. Look after it ◄── 5. Give players the game (client / launcher) ◄─┘
```

## 1. Choose where the server runs (5 minutes)

| You want | Choose | You need |
|---|---|---|
| Friends anywhere on the internet can play | **A VPS** (a rented Linux server) | Ubuntu 22.04+ or Debian 12+, 2 CPU, 4 GB RAM, 20 GB disk (about US$10-20 a month). A domain name is optional |
| Just you, or people in your house | **This computer** | A Mac (with Homebrew) or a Linux PC (Debian/Ubuntu) |
| You already use Docker | **Docker** | Docker Desktop or Docker Engine |

Everything below works for all three; the differences are marked **VPS**, **Local** or **Docker**.

## 2. Get the files (5 minutes)

On the machine that will run the server, open a terminal and type:

```bash
git clone https://github.com/THE-ACCOUNT/THE-REPOSITORY.git godswar
cd godswar
```

(Use the address of the GitHub page you got this project from: the green "Code" button shows it. No git? Download the ZIP from the GitHub page and
unpack it, then `cd` into the folder.)

**VPS:** connect first with `ssh root@YOUR-SERVER-IP` (your provider's panel shows the IP and the root password or key).

## 3. Run the setup script (15-30 minutes, mostly waiting)

```bash
sudo ./setup.sh
```

**Local on a Mac:** run `./setup.sh` without `sudo`. **Docker:** `./setup.sh --docker`.

It asks a few questions. The answer in [brackets] is the default; press Enter to accept it.

| Question | What to answer |
|---|---|
| 1, 2 or 3 | 1 = VPS, 2 = this computer, 3 = Docker |
| Address players connect to | VPS: press Enter (it found your public IP). Home network: your computer's LAN IP, e.g. 192.168.1.20 |
| Server name | Anything, e.g. "My GodsWar" |
| Administrator account name | Lowercase letters and digits, 4-16, e.g. `admin` |
| Ports | Press Enter three times (6999, 7000, 9090) |
| Edition | `reborn` (raised limits) or `classic` (original game) |
| Sign-up website | VPS: yes. It gives players a page to create accounts |
| Domain | Leave empty if you have none (you get a free `your-ip.sslip.io` address with HTTPS) |

Then it installs everything, builds the server, loads the game world (no players) and tests a login. At the end it
prints a summary: **keep it**. It shows the address, your admin name and where the admin password is.

Run it again any time: it keeps your answers, passwords and database. `sudo ./setup.sh --dry-run` shows what it
would do without changing anything.

## 4. Your logins (2 minutes)

| Login | Name | Password |
|---|---|---|
| Game administrator (GM commands on) | the name you chose | `sudo cat /etc/godswar/admin_password` (Mac local: `cat local/secrets/admin_password`) |
| New password for it | | `sudo ./setup.sh --reset-admin-password` |
| More game accounts | | the sign-up website, or the "More accounts" line of the summary |
| Database | `godswar` | `sudo cat /etc/godswar/db_password` (you rarely need it) |
| Web editor (optional: `sudo ./setup.sh --editor`) | | open it through an SSH tunnel, as the summary shows |

In the game, type `/commands` in chat as the administrator to see the GM commands.

## 5. Give your players the game (20 minutes)

The game client (the program players run) belongs to its owners and is **not** in this project. Use a copy you obtained
legitimately; [docs/CLIENT.md](docs/CLIENT.md) explains which version works.

**Simplest: point a client at your server.** On each player's computer (or once, before you share the folder):

```bash
python3 tools/point-client.py "PATH/TO/GodsWar/Client" YOUR-SERVER-IP
```

That sets the address and port in the client's `config.ini` (a backup is kept). Windows players then run `GodsWar.exe`;
Mac and Linux players run it with Wine.

**Nicer: your own launcher.** The launcher is a small program players download from your website. It installs the game,
keeps it up to date and shows your news. It needs [Go](https://go.dev/dl/) on the machine that builds it.

```bash
tools/make-launcher.sh
```

Run it on the server after setup (it reads the address and keys setup made), or on a Mac with
`tools/make-launcher.sh --site YOUR-SITE --key update-public.b64` to also get the Mac app (copy `update-public.b64` from
`/etc/godswar/` on the server). The launchers land in `dist/launcher/`. To put them and your client on the website,
see [launcher/README.md](launcher/README.md) (`launcher/publish_downloads.sh`; it signs with the private half of the
same key, which stays on your server or in `local/`).

**Players then:** open your sign-up website, create an account, download the launcher (or your client), and log in.

## 6. Look after it

On a VPS or Linux PC (on a Mac local install use `local/godswar start`, `stop`, `restart`, `status` or `logs` instead of the
systemctl and journalctl lines):

| Task | Command |
|---|---|
| Is it running? | `systemctl status godswar` |
| Restart / stop / start | `sudo systemctl restart godswar` (or `stop`, `start`) |
| See what it is doing | `journalctl -u godswar -f` (Ctrl+C to leave) |
| Back up the database | `sudo -u postgres pg_dump godswar \| gzip > godswar-$(date +%F).sql.gz` |
| Close sign-ups | `sudo touch /etc/gwsignup/closed` |
| Update to a newer version of this project | `git pull` then `sudo ./setup.sh` again |
| Turn on sign-up emails | [docs/WEBSITE.md](docs/WEBSITE.md) (a free Resend account) |

**Players cannot connect?** Check, in this order: the server is running (above); the summary's address is the one in
the client; your hosting provider's own firewall panel allows TCP 6999 and 7000 (setup opens them on the server itself);
at home, your router forwards 6999 and 7000 to your computer.

More detail: [docs/INSTALL-VPS.md](docs/INSTALL-VPS.md), [docs/INSTALL-LOCAL.md](docs/INSTALL-LOCAL.md),
[docs/EDITIONS.md](docs/EDITIONS.md), [docs/WEBSITE.md](docs/WEBSITE.md).
