# Heroes Watch website

Heroes Watch is a C# ASP.NET Core Razor Pages fan portal. Latest (`/`) opens with the newest published story. The masthead features up to five recent stories from the editorial catalog in `Reading/`. Each article has a permanent address under `/articles/`. News, Reviews, Features, Guides and Downloads have separate feeds.

The Installments rail opens game-specific feeds at `/heroes/1` through `/heroes/8`. Olden Era uses the catalog code `HOMM8` and the route `/heroes/8`. Worlds & Lore opens at `/lore` and discussion categories at `/boards`. Other Platforms (`/platforms`) lists community resources. Unfinished services have individual status pages. `/healthz` returns `Healthy`.

## Member accounts

Open `/login` to use a configured sign-in method. An email code works once in the requesting browser and expires after five minutes. A Google or Yandex handoff, including any subsequent email proof, shares one five-minute deadline. The member cookie persists across browser restarts and expires after 24 hours without recognised site activity.

The site links a Heroes Community profile automatically when the account's verified email matches an opt-in, moderator-approved roster entry. An available, valid forum handle becomes the initial Heroes Watch nickname if the member has not chosen one. Members who still need a nickname can select **Choose nickname** in the signed-in navigation. The nickname opens the member’s public profile at `/u/hero/{handle}`. Each new member receives a permanent profile address automatically. The owner can open Account settings from their public page. The `/account` page also lets members edit their local nickname, link a sign-in provider, and manage a private, self-reported forum shortcut. The public account privacy page is at `/privacy`.

The public profile shows a display name and a Reputation score with one navy forum icon. Public requests read cached local data. Private Account settings queue due forum updates without waiting for the external site. A verified forum rank can contribute to public Reputation and an unverified shortcut reading is private. New members can use their first nickname for this lookup in the same form. Members can disconnect a source in Reputation details. A successful refresh replaces the dated forum reading. Local moderator awards and deductions stay with the Heroes Watch account.

Local development uses the operating system's per-user application data directory under `HeroesWatch/accounts`. Set `Accounts__DataDirectory` to an absolute private directory outside `wwwroot` for an isolated test account store. The [deployment guide](deploy/README.md#member-accounts) lists the mail and provider settings.

## Remote development in Rider

Use Rider Remote Development over SSH with the development account on the VPS. Open `/srv/heroeswatch/source/src/web/HeroesWatch.sln`. Source files and builds stay on the VPS; use Rider Commit, Push and Pull with the existing GitHub origin. GitHub Desktop and other contributors can pull the same branch normally.

Run development previews on loopback port 5081, separate from the production service on 5080. Use Rider port forwarding to preview the page.

## Local development

Open `src/web/HeroesWatch.sln` in JetBrains Rider, select the .NET 10 SDK, and run the **HeroesWatch** launch profile. The local address is `http://localhost:5081`.

The project targets portable `net10.0`, leaves the runtime identifier unset, and builds on macOS, Linux and Windows with the .NET 10 SDK. The SQLite NuGet package supplies the native library for each supported platform. Publish the application with its complete `runtimes/` directory. The project's `.editorconfig` specifies UTF-8 for website files.

From this directory:

```sh
dotnet build HeroesWatch.sln
dotnet run --project HeroesWatch.Web.csproj --launch-profile HeroesWatch
```

## Publish

```sh
dotnet publish HeroesWatch.Web.csproj --configuration Release --no-self-contained --output bin/publish
dotnet bin/publish/HeroesWatch.Web.dll
```

`UseAppHost=false` produces portable managed output. Install the ASP.NET Core 10 runtime on the destination. Build output and Rider workspace state are ignored by Git.

The VPS-specific service and reverse proxy configuration live in `deploy/`. The website does not yet access the existing database in `../db`.

The interface textures are stored in `wwwroot/images`; their original sources and checksums are recorded in [TEXTURES.md](TEXTURES.md).
