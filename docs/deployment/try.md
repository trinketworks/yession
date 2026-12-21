# Try Yession

This file is a procedure for a coding agent. The procedure starts Yession on the machine of
one person, for a first look. A person can also do each step by hand.

Try is one of the deployments of Yession.
[The deployment guide](https://github.com/trinketworks/yession/blob/master/docs/deployment/README.md)
compares it with the deployments for a team.

Status: we ran stage 1 on Linux x64 with release `16.12.4-beta.1`, without the sign-in to
Claude. We did not yet run it on macOS or on WSL. We ran stage 2 as far as the clone of the
repository, and did not run the container.

## What the procedure does

- It downloads the newest release from GitHub and checks the checksum of the download.
- It installs the release into one directory, `~/yession-try`. It installs no global command.
  `npm` keeps its usual cache and a log in `~/.npm`.
- It starts the Manager on `127.0.0.1:8321`. No other machine can connect to it.
- It asks the person to sign in to Claude in the browser.

To delete everything, do the steps in [Stop and delete](#stop-and-delete).

## Rules for the agent

1. Do not ask the person for a token, a key or a password. The person signs in in the browser.
2. Do not read, print or store a credential.
3. Ask the person before you install a system package or a different version of Node.
4. Do not change `--auth localhost`. Do not make the Manager available to another machine.
5. If a step fails, stop. Show the person the command and its output.
6. Before step 7, tell the person what [Commands are not confined](#commands-are-not-confined) says.

## Commands are not confined

This procedure sets two sandbox backends to `host`. A command that a person or the agent
runs in a session then runs as the person, with the files and the network of the person.
Your own coding agent has the same access.

Yession confines commands by default. The confinement needs tools that a first look must
not have to install.
[sandboxes.md](https://github.com/trinketworks/yession/blob/master/docs/deployment/sandboxes.md)
lists the backends.

## Stage 1: a session on this machine

Stage 1 needs Node, `curl` and `tar`. It needs no compiler, no Docker and no GitHub account.

### 1. Check Node

```sh
node --version
```

The version must be 24.14 or later. If it is not, stop and ask the person.

### 2. Download the newest release

```sh
mkdir -p ~/yession-try/download
cd ~/yession-try/download
url=$(curl -fsSL 'https://api.github.com/repos/trinketworks/yession/releases?per_page=1' \
  | node -e 'let s="";process.stdin.on("data",d=>s+=d).on("end",()=>console.log(JSON.parse(s)[0].assets.find(a=>a.name.endsWith(".tgz")).browser_download_url))')
echo "$url"
curl -fsSLO "$url"
curl -fsSLO "${url%/*}/SHA256SUMS"
```

The address must start with `https://github.com/trinketworks/yession/releases/download/`.
If it does not, stop.

Each release is a prerelease, so GitHub has no `releases/latest` address for this
repository. The first command finds the newest release through the API.

GitHub permits 60 of these API requests each hour from one address. Above that number,
`curl` stops with the error 403 or 429, and `url` stays empty. Wait, then do the step again.

### 3. Check the checksum

On Linux:

```sh
cd ~/yession-try/download
sha256sum -c --ignore-missing SHA256SUMS
```

On macOS:

```sh
cd ~/yession-try/download
shasum -a 256 -c --ignore-missing SHA256SUMS
```

The output must have a line that ends with `.tgz: OK`. If it does not, delete
`~/yession-try/download` and stop.

### 4. Install the release

```sh
mkdir -p ~/yession-try/app
tar -xzf ~/yession-try/download/yession-*.tgz --strip-components=1 -C ~/yession-try/app
(cd ~/yession-try/app && npm ci --omit=dev)
node ~/yession-try/app/bin/yession-manager.js --version
```

After `npm ci`, the directory uses approximately 430 MB. `npm` can print warnings about
install scripts and about an audit. A warning is not a failure. A failure is an exit code
that is not 0.

The last command must print the version of the release.

Do not run `npm install -g`. This procedure runs the Manager by its path.

### 5. Write the resources profile

```sh
cat > ~/yession-try/resources.yaml <<'EOF'
version: 1
resources: {}
sandboxes:
  default: {}
EOF
```

The profile gives each session one sandbox, `default`. A terminal that names no sandbox
opens there. Without the profile, a session cannot open a terminal.

### 6. Check the configuration

```sh
cd ~/yession-try
export YESSION_SESSION_RESOURCES="$HOME/yession-try/resources.yaml"
export YESSION_SESSION_WORK_BACKEND=host
export YESSION_SESSION_GIT_BACKEND=host
node app/bin/yession-manager.js --auth localhost --secrets ephemeral \
  --data-dir "$HOME/yession-try/data" --check
```

The output must show these three things:

- `trust rule` is `localhost`.
- `secrets` is `ephemeral`.
- The `inherited` line names the three `YESSION_SESSION_*` variables. It also names
  `YESSION_SPAWN_MAIN`, which the Manager sets.

`--check` starts nothing.

### 7. Start the Manager

Start the same command without `--check`, as a background process. Give it the same three
variables. Write its output to `manager.log` and its process id to `manager.pid`.

```sh
cd ~/yession-try
export YESSION_SESSION_RESOURCES="$HOME/yession-try/resources.yaml"
export YESSION_SESSION_WORK_BACKEND=host
export YESSION_SESSION_GIT_BACKEND=host
nohup node app/bin/yession-manager.js --auth localhost --secrets ephemeral \
  --data-dir "$HOME/yession-try/data" > manager.log 2>&1 &
echo $! > manager.pid
```

`nohup` keeps the Manager alive after the shell that started it stops.

The Manager is ready when `manager.log` has a line with the words `management UI at`.
That line has the address. If the line is not there after 60 seconds, stop.

If the log says that port 8321 is in use, start the Manager again with `--port 0`. The
system then chooses a port, and the `management UI at` line has the new address.

Keep the Manager process alive. The sessions stop when the Manager stops.

### 8. Give the session to the person

Tell the person to open the address from step 7 and to do these steps:

1. Select `local-session`. The session opens in a new tab, at an address of its own.
2. The session asks "which repository?". Select the cross at the top of that question. The
   question goes away, and the session has no repository.
3. In the sidebar, find `agent` and select **Connect**.
4. Select **Connect Claude**, then **Approve on claude.ai**.
5. Copy the code that claude.ai shows. Paste it into **Code from claude.ai**. Select
   **Complete**.
6. Write a message in the box at the bottom, and send it.

**Connect Claude** signs in with a Claude subscription. The link **use a token instead**
accepts a token from `claude setup-token`, or an API key from the Claude Console.

`--secrets ephemeral` keeps the sign-in in memory. The sign-in ends when the Manager stops.

These things on the page are correct and need no action:

- Below "which repository?", the page says that it could not list your repositories. You
  connected no GitHub account, and stage 1 needs none.
- Before the sign-in, the sidebar says `STATUS` `no agent`. The page says "no Claude
  account connected for this deployment" below the message box.
- The sidebar says `ENVIRONMENT` `NOT STARTED` until the first terminal opens.

### 9. Show what the people in a session share

Tell the person to do these steps:

1. Open a private window, or a different browser. Go to the address from step 7 with
   `sessions/local-session/open` after it, for example
   `http://127.0.0.1:8321/sessions/local-session/open`. Put the two windows side by side.
2. The second window is a second person. Each window has a name that Yession made, such
   as `quiet-lynx`. The sidebar shows the two names under `IN THIS SESSION`.
3. Type in the message box of one window. Do not send. The other window shows the draft
   while you type, with the name of its author. The draft is in the place of that
   window's message box. **+ New message** there starts a message of its own.
4. In the first window, select **terminals**, then **New terminal**. The terminal is
   `term 1`.
5. In the second window, select `term 1` in the sidebar.
6. In the first window, type a command in the `$` box below the terminal, and push
   Enter. The second window shows the command while you type, and then its output.
7. Ask the agent to run a command. The two windows show its work.

Stage 1 is complete.

## Stage 2: a real repository

Stage 2 is for a person who wants to see the agent work on code. The example is this
repository, `trinketworks/yession`.

Stage 2 needs a Docker daemon. The sandbox of a repository is a container, and this
repository declares one in its `yession.yaml`.

### 10. Check Docker

```sh
docker info
```

If the exit code is not 0, stop. Tell the person that stage 2 needs Docker to run.

### 11. Add the repository

Tell the person to do these steps:

1. Open the address of the Manager and select **Create**. A new session opens.
2. In "which repository?", paste `https://github.com/trinketworks/yession`.
3. Select the branch `master`, then **Start**.

The repository is public, so the session reads it without a GitHub sign-in. The session
clones the repository and starts its sandbox, `dev`.

The first start of `dev` takes several minutes. Docker downloads the `nixos/nix` image,
and the sandbox then assembles its development shell. `dev` can use 5 GiB of memory.

If the page says `docker sandbox failed`, the session could not connect to the Docker
daemon.

### 12. Connect GitHub, if the person wants to push

A push or a pull request needs a GitHub sign-in. Tell the person to do these steps:

1. Select **settings** at the bottom of the sidebar, then **connections**, then **GitHub**.
2. Select **use a token instead**, and paste a personal access token.

This procedure registers no GitHub App, so **Connect GitHub** has no application to sign in
with. [github.md](https://github.com/trinketworks/yession/blob/master/docs/deployment/github.md)
describes the GitHub App.

## Stop and delete

1. Stop the Manager. Its sessions stop with it.

   ```sh
   kill "$(cat ~/yession-try/manager.pid)"
   ```

   Then open the address from step 7. The browser must not get an answer.

2. Delete the directory:

   ```sh
   rm -rf ~/yession-try
   ```

3. After stage 2, Docker keeps the `nixos/nix` image. `docker image rm nixos/nix` deletes it.

`npm` keeps its cache and its logs in `~/.npm`. `npm cache clean --force` deletes the cache.

## Next

A second person on a different machine needs a deployment that knows who each person is.
[tailscale.md](https://github.com/trinketworks/yession/blob/master/docs/deployment/tailscale.md)
describes one on Tailscale. There, each person connects their own Claude account, and a turn
runs on the account of the person who asked.
