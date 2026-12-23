# Heroes Watch website

Heroes Watch is a C# ASP.NET Core Razor Pages fan portal. Latest (`/`) opens with the newest published story. The masthead features up to five recent stories from the editorial catalog in `Reading/`. Each article has a permanent address under `/articles/`. News, Reviews, Features, Guides and Downloads have separate feeds.

The Installments rail opens game-specific feeds at `/heroes/1` through `/heroes/8`. Olden Era uses the catalog code `HOMM8` and the route `/heroes/8`. Worlds & Lore opens at `/lore` and discussion categories at `/boards`. Other Platforms (`/platforms`) lists community resources. Unfinished services have individual status pages. `/healthz` returns `Healthy`.

## Reading and publishing news

The masthead shows up to three stories at once. Scroll the wheel, swipe vertically or focus a story and use the arrow keys to browse. Enter opens the focused story. Hover and focus suspend rotation, and manual turns pause it. Space toggles rotation. A reduced-motion preference starts the carousel paused.

Give every published story a stable slug, publication date, descriptive cover and short masthead headline. Register it in `Reading/EditorialCatalog.Content.cs`. Simple articles use the report template. Illustrated stories select a Razor partial in `Pages/Shared`. Use the original release date for the story and keep event deadlines, sale regions and price checks in its copy. Each still and video chapter needs a working link with JavaScript off.

The public catalog drives the canonical URLs, sharing previews, article metadata and `/sitemap.xml`. The sitemap keeps article covers and includes Google News fields for news from today and yesterday in UTC. `/robots.txt` advertises the same sitemap. Submit it once per property. Keep ownership verification files outside the repository and release, as described in the [deployment guide](deploy/README.md). Check a published build with `python3 tests/game_navigation.py <publish-directory>` and the [browser suite](tests/browser_checks.py) before release.

## Member accounts

Open `/login` to use a configured sign-in method. An email code works once in the requesting browser and expires after five minutes. A Google or Yandex handoff, including any subsequent email proof, shares one five-minute deadline. The member cookie persists across browser restarts and expires after 24 hours without recognised site activity.

The site links a Heroes Community profile automatically when the account's verified email matches an opt-in, moderator-approved roster entry. An available, valid forum handle becomes the initial Heroes Watch nickname if the member has not chosen one. Members who still need a nickname can select **Choose nickname** in the signed-in navigation. The nickname opens the member’s public profile at `/u/hero/{handle}`. Each new member receives a permanent profile address automatically. The owner can open Account settings from their public page. The `/account` page also lets members edit their local nickname, link a sign-in provider, and manage a private, self-reported forum shortcut. The public account privacy page is at `/privacy`.

The public profile opens with the member’s name and server-assigned status. About shows the verified Heroes Community profile link, its cached Quality Count and its star count in purple. News Reputation is a separate value, currently zero for every member. The designated honorary badge displays 7 and five purple stars. Account settings show the saved score above sign-in methods. Stop updates preserves the private reading, its existing visibility and the refresh deadline. Resume updates allows future checks. Verified sources can refresh automatically after 24 hours. Private shortcuts require an explicit request.

A forum username or profile link entered on Login is a private draft for up to 15 minutes. A member must sign in and confirm it in Account settings. Heroes Watch never requests a forum password.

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
