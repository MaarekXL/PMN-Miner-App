# PMN Miner App

PMN Miner App is a [Parmeton Network](https://parmeton-network.com/) mining console for Keryx on Windows x64 and Debian 13 amd64. It provides solo and pool mining on NVIDIA GPUs, hashrate history, GPU telemetry, power controls, and session rewards. The interface supports English and French.

## Getting started on Windows

1. Extract the portable Windows package into a writable folder.
2. Extract [Keryx Miner 0.6.4-PoM for Windows](https://github.com/Keryx-Labs/keryx-miner/releases/tag/v0.6.4-PoM) into `miner`, including its DLLs. This miner requires NVIDIA driver 595 or later.
3. For solo mining, place the [Keryx Node 1.6.9-PoM](https://github.com/Keryx-Labs/keryx-node/releases/tag/v1.6.9-PoM) Windows binaries in `keryxd`, then start and sync the node. For pool mining, enter a Keryx Stratum v3 URL. The optional [Suprnova 0.18.4](https://github.com/ocminer/keryx-miner-supr/releases/tag/v0.18.4) Windows NVIDIA package goes in `miner-suprnova` or can be selected with **Browse**.
4. Open `PmnMinerApp.exe`, enter your `keryx:` address, and select your GPUs. In solo mode, use **Authorization** if the miner requests an escrow certificate.
5. Choose **Start**. Select **Yes** to create a session or **No** to resume the latest compatible session for the same wallet, mining mode and GPUs. Resuming keeps the saved rates and excludes time spent stopped.

The portable package includes the .NET runtime. Download the miner and node separately using the links above. The first mining run may download a PoM model. The app imports existing preferences on first use and saves them in `%LOCALAPPDATA%\PmnMinerApp\settings.json`.

## Debian 13

Download the [Debian 13 amd64 package](https://github.com/MaarekXL/PMN-Miner-App/releases/latest) and install the downloaded file with APT. Open **PMN Miner App** from your application menu or run `pmn-miner-app`. The package includes the .NET runtime. The [Debian package setup guide](linux/packaging/README.Debian) covers NVIDIA driver requirements, the separate Linux miner downloads and per-user tool directories.

Build the package with `./linux/packaging/build-deb.sh` using the .NET 10 SDK, Python 3 and `dpkg-deb`. See the [Debian 13 build and setup guide in French](linux/DEBIAN13.md) for the portable build and validation details.

## Keryx session rewards

- **Solo.** Local miner statistics show accepted blocks and the wallet escrow tracked by the miner. The Keryx explorer verifies accepted coinbase outputs and on-chain payouts from escrow claims reported by this miner. Coinbase amounts cover the configured payout address and can include inference rewards or other rigs using the same address.
- **Suprnova.** The public pool API supplies pending credits, confirmed credits and payout transaction IDs. The explorer verifies how much was received after transaction fees. Only confirmed credits enter the estimated result. Totals cover the payout address across its workers. The pool's response limits can leave historical coverage incomplete. Individual payouts are verified independently and incomplete coverage is shown alongside the verified amounts.
- **Session totals.** Credited and Paid are separate figures. Payouts received during a session may settle older rewards. SQLite stores checked transactions and Solo scan checkpoints in `%LOCALAPPDATA%\PmnMinerApp\rewards.sqlite`. Session Rewards, History and CSV use the same session projection. The card shows the last verification time and its coverage. Ended sessions are checked again in the background while the app runs, with pending checks resumed on reopening. Only the derived verification cache is trimmed, to 8,192 checked transactions and 4,096 deferred lookups. Session rewards and scan checkpoints are retained.

## Inference Service

The Controls panel shows the configured payout address's answered inferences, paid answers, standing, consecutive misses, and lifetime strikes. Data comes from the public Keryx explorer and refreshes about once a minute, including while mining is stopped. Pool inference activity follows the payout address used by the pool.

## Session history and GPU energy

Open **Session history** to review past sessions and export a CSV. Each session records duration, average hashrate, per-GPU accepted and rejected counts, and the KRX credited and paid during mining when reward data is available. Select an ended session and choose **Delete session** to remove its statistics. Recorded wallet payouts remain available in CSV exports. Use **Verify rewards** to reconcile the selected session with its source. Its transaction list and CSV use the same mining intervals and each payment's on-chain time. Previously saved wallet payouts outside those intervals remain available separately in the CSV. Use **Compare sessions** to see two sessions side by side by average hashrate, credited KRX per hour, credited KRX per kWh, and estimated net result.

The power card and history show GPU energy in kWh using measured power samples. Energy and average hashrate cover sampled intervals, and gaps are skipped. The comparison leaves KRX per kWh and the estimated net blank when a selected GPU has no energy measurement. Set an optional electricity rate in €/kWh and a reference price in €/KRX with up to seven decimals. While mining, saving rates updates only the running session. When mining is idle, saving rates sets the defaults for new sessions. History and CSV exports use the rates recorded for each session. The estimate values credited KRX at that session's price and subtracts the recorded GPU electricity cost. Sessions recorded before v1.0.0 show an estimated result only if a session-specific KRX price is available. Session records and valuation settings are stored locally in `%LOCALAPPDATA%\PmnMinerApp\sessions`.

## Mining alerts

Windows displays one notification after five continuous minutes of measured zero hashrate while mining is expected. The timer resets when hashrate resumes or the miner enters an inference pause. Adjust the GPU warning temperature in **GPU power**. Temperature warnings appear in the app and Activity Log.

## Activity Log and solo readiness

The Activity Log displays up to 4,096 recent messages from the miner, node and application. Choose **Full**, **Pruned** or **Minimal**. Pruned groups recurring telemetry and relay messages and offers a recent preview for each group. **Copy view** copies the current projection. **Export raw** streams all captured lines from the current app run, including messages received while paused. The temporary raw archive is released on exit. The filter choice is saved on exit.

Solo start uses the configured local node's gRPC `GetSyncStatus` response. The IBD percentage reports phase progress. Start becomes available when the node confirms synchronization and the remaining launch checks pass. The app verifies the node again before launch.

## Build and test

Run these commands from the repository root with the .NET SDK on Windows.

```powershell
dotnet build src/PmnMinerApp.csproj -c Release
dotnet run --project src/Tests/PmnMinerApp.SmokeTests.csproj -c Release
dotnet publish src/PmnMinerApp.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=none -o artifacts/PMN-Miner-App-win-x64
```

## Version releases

Push a new tag such as `v1.2.3` to build the Windows x64 ZIP and the Debian 13 amd64 package. The release workflow takes the version from the tag and publishes both files on one GitHub release after both builds and their smoke tests pass. Tags such as `v1.2.3-rc.1` create prereleases. The Actions **Run workflow** button builds a specified version for testing without publishing a release.

## Typography

The app bundles [Unbounded](https://github.com/googlefonts/unbounded) for headings and [Hanken Grotesk](https://github.com/marcologous/hanken-grotesk) for interface text. Both are distributed under the SIL Open Font License, included with the source and Windows package.
