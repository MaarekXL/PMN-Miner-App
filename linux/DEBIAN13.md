# PMN Miner App sur Debian 13

Ce port part de PMN Miner App 1.0.4, commit `18f8ec25943858f96f2d83017555024f878e3e83`. Il cible un bureau Debian 13 **amd64**, avec X11 ou une session Wayland équipée de XWayland. Le projet Linux utilise Avalonia et .NET 10. Les services C# de minage, de télémétrie, de journalisation, de synchronisation gRPC et de récompenses SQLite sont partagés avec le projet Windows. [Dépôt d’origine](https://github.com/MaarekXL/PMN-Miner-App/tree/18f8ec25943858f96f2d83017555024f878e3e83) · [Intégration Linux d’Avalonia](https://docs.avaloniaui.net/docs/platform-specific-guides/linux)

## Installer le paquet Debian

Téléchargez `pmn-miner-app_1.0.4-1_amd64.deb`, puis installez-le avec APT. [Release 1.0.4](https://github.com/MaarekXL/PMN-Miner-App/releases/tag/v1.0.4)

```bash
sudo apt install ./pmn-miner-app_1.0.4-1_amd64.deb
pmn-miner-app
```

Le premier lancement crée les dossiers `miner/`, `miner-suprnova/` et `keryxd/` dans `${XDG_DATA_HOME:-$HOME/.local/share}/PmnMinerApp`. Placez-y les binaires du mode choisi. Pour personnaliser les chemins, copiez `/usr/lib/pmn-miner-app/appsettings.json` dans le dossier utilisateur de l’application et modifiez cette copie.

## Utiliser la version portable

Installez les bibliothèques nécessaires au bureau et au runtime inclus. Depuis une session Wayland, installez aussi `xwayland` si votre bureau ne le fournit pas déjà. [Dépendances .NET pour Debian 13](https://learn.microsoft.com/en-us/dotnet/core/install/linux-debian#dependencies) · [Bibliothèques Linux Avalonia](https://docs.avaloniaui.net/docs/deployment/docker)

```bash
sudo apt install ca-certificates libc6 libgcc-s1 libgssapi-krb5-2 libicu76 \
  libssl3t64 libstdc++6 tzdata libx11-6 libice6 libsm6 libfontconfig1 \
  fonts-dejavu-core
tar -xzf PMN-Miner-App-1.0.4-debian13-amd64.tar.gz
cd PMN-Miner-App-1.0.4-debian13-amd64
./PmnMinerApp
```

Le dossier extrait doit être accessible en écriture pour l’utilisateur. Le runtime .NET est fourni dans l’archive portable.

## Ajouter les binaires de minage

Les chemins du tableau sont relatifs au dossier de données utilisateur avec le paquet Debian et au dossier extrait avec la version portable.

| Mode | Binaire à fournir | Pilote NVIDIA publié par le projet amont |
| --- | --- | --- |
| Solo ou pool Stratum v3, mineur de référence | Extraire l’archive Linux amd64 dans `miner/`, avec `miner/keryx-miner` et ses bibliothèques au même niveau | **595 ou ultérieur**. [Keryx Miner 0.6.4-PoM](https://github.com/Keryx-Labs/keryx-miner/releases/tag/v0.6.4-PoM) |
| Solo, nœud local géré | Extraire `keryx-node-v1.6.9-PoM-linux-amd64.zip` dans `keryxd/`, avec `keryxd/keryxd` | Pilote GPU facultatif pour le nœud. [Keryx Node 1.6.9-PoM](https://github.com/Keryx-Labs/keryx-node/releases/tag/v1.6.9-PoM) |
| Pool Suprnova | Extraire l’archive Linux NVIDIA compatible dans `miner-suprnova/`, avec `miner-suprnova/run.sh` au premier niveau, ou sélectionner ce lanceur dans l’application | **570+** pour le paquet moderne, **550+** pour le paquet ancien et les GPU compatibles. [Suprnova 0.18.4](https://github.com/ocminer/keryx-miner-supr/releases/tag/v0.18.4) · [Compatibilité publiée par le pool](https://krx.suprnova.cc/StartMining.html) |

Vérifiez le pilote réellement chargé avec `nvidia-smi`. Le pilote 550 fourni par Debian 13 et ses rétroportages est inférieur aux minima du mineur de référence et du paquet Suprnova moderne. NVIDIA publie un dépôt pour Debian 13 amd64 avec une branche 595. La commande de réglage de la puissance demande des privilèges sur les GPU compatibles. L’application utilise les droits de l’utilisateur courant et journalise un refus du pilote. [Paquets Debian](https://packages.debian.org/search?keywords=nvidia-driver) · [Guide NVIDIA pour Debian](https://docs.nvidia.com/datacenter/tesla/driver-installation-guide/latest/debian.html) · [Documentation de nvidia-smi](https://docs.nvidia.com/deploy/nvidia-smi/index.html#pl-power-limit-power-limit)

Si l’extraction a supprimé la permission d’exécution, rétablissez-la sur les fichiers que vous avez installés. Conservez l’arborescence complète de Suprnova, car son lanceur prépare les chemins de ses bibliothèques. [Utilisation du lanceur Suprnova](https://krx.suprnova.cc/StartMining.html)

```bash
chmod +x miner/keryx-miner
chmod +x keryxd/keryxd
chmod +x miner-suprnova/run.sh
```

En solo, attendez que l’interface confirme la synchronisation gRPC du nœud avant de démarrer. En pool, renseignez le portefeuille `keryx:` et l’URL Stratum v3. La première exécution peut télécharger Kubo et des modèles PoM. Le mineur Keryx de référence lancé par l’application reçoit son propre répertoire de travail comme dossier personnel pour faire correspondre le dépôt Kubo à `miner/.ipfs`. Le nœud géré utilise `KeryxData/` par défaut. Les exécutables et le répertoire du nœud sont configurables dans `appsettings.json`. [Gestion de Kubo dans le mineur amont](https://github.com/Keryx-Labs/keryx-miner/blob/v0.6.4-PoM/src/ipfs.rs)

Les réglages, l’historique et la base de récompenses sont enregistrés sous `${XDG_DATA_HOME:-~/.local/share}/PmnMinerApp`. Pour importer une installation Windows, fermez les deux applications avant de copier `settings.json`, `sessions/` et `rewards.sqlite` depuis `%LOCALAPPDATA%\PmnMinerApp`. Sélectionnez de nouveau le lanceur Suprnova après import si le chemin enregistré pointe vers un fichier Windows. L’icône de zone de notification dépend de l’environnement de bureau. Les notifications système utilisent `notify-send`, fourni par le paquet facultatif `libnotify-bin`. L’alerte reste visible dans le journal en l’absence de ce programme.

## Compiler depuis le dépôt

Depuis la racine du dépôt, utilisez le SDK .NET 10. Le script de création du paquet utilise aussi Python 3 et `dpkg-deb`. La suite de tests existante cible .NET 8 et peut être lancée avec les runtimes .NET et ASP.NET Core 8, ou avec .NET et ASP.NET Core 10 en autorisant la montée de version du runtime comme ci-dessous. [Installation des SDK .NET sur Debian](https://learn.microsoft.com/en-us/dotnet/core/install/linux-debian)

```bash
dotnet build linux/PmnMinerApp.Linux.csproj -c Release
DOTNET_ROLL_FORWARD=Major dotnet run --project src/Tests/PmnMinerApp.SmokeTests.csproj -c Release
dotnet publish linux/PmnMinerApp.Linux.csproj -c Release -r linux-x64 --self-contained true \
  -p:DebugType=none -o artifacts/PMN-Miner-App-1.0.4-debian13-amd64
./linux/packaging/build-deb.sh artifacts
```

## Validation

- Compilation, publication autonome linux-x64 et démarrage graphique vérifiés sous Debian 13.8 amd64 avec Xvfb et Fluxbox.
- Tests existants réussis, dont gRPC local, historique, récompenses et journal. Tests Linux ajoutés pour les chemins des binaires, l’environnement CUDA, le dossier Kubo du mineur de référence et l’arrêt par SIGINT des deux lanceurs simulés.
- Parcours graphique vérifié avec un faux GPU NVIDIA et un pool local simulé. Création et arrêt de session, tracé du débit, persistance de l’historique, export CSV et verrou d’instance vérifiés. Le mineur reçoit SIGINT à l’arrêt. La compilation Windows a aussi été vérifiée depuis Debian.
- Un essai avec un GPU NVIDIA physique reste nécessaire pour confirmer un cycle de minage complet en solo et en pool, l’inférence PoM et la modification réelle de la limite de puissance. La session Wayland et la zone de notification restent à valider sur un bureau réel.
