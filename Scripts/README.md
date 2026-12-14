# Scripts

`build.cmd` (double-click it, or run it from a terminal) makes the next stable version of DiffusionNexus in
`E:\StableVersion`, the same way CodeSwitchX, ContentAutomatorX and RawCutX do. A zip to hand to
another machine is `publish.ps1` in the repo root, not this. Full help:
`Get-Help .\Scripts\build.ps1 -Full`.

## build.cmd / build.ps1

`build.cmd` runs `build.ps1` and hands it every parameter. Use the `.cmd`: a fresh Windows refuses to run a
`.ps1` that is typed into PowerShell.

The stable build:

1. Checks that you are on `develop`, with no uncommitted or untracked files, level with origin.
2. Builds the solution in Release and runs the tests. A red suite stops everything before anything
   is published.
3. Publishes into `E:\StableVersion\DiffusionNexus-<version>`. It is the same self-contained
   single-file build that `publish.ps1` makes for a release.
4. Links that folder to your shared data in `E:\StableVersion\DiffusionNexus-data` (see below).
5. Points the `E:\StableVersion\DiffusionNexus` junction at the new folder and writes a
   `Diffusion Nexus` Start Menu shortcut through that junction, so a taskbar pin always opens the
   newest build.

Older versions stay beside the new one. Delete them by hand when you like.

### Another folder than `E:\StableVersion`

A PC without a drive `E:` names another folder in the user environment variable
`STABLE_VERSION_ROOT`. CodeSwitchX sets it under Settings > Yard, for all its apps at once. By hand:

```powershell
[Environment]::SetEnvironmentVariable('STABLE_VERSION_ROOT', 'D:\StableVersion', 'User')
```

Wherever this page says `E:\StableVersion`, it then means that folder. The script reads the saved
value, so a terminal that was open before the change uses the new folder too. Before anything is
built, it stops when the value is no full path, when the drive is not there, when the folder is
inside the repo, when it is an installed version or lies in one, when it holds a real folder named `DiffusionNexus` (a clone of this repo, say), and
when no folder link can be made in it (a network share, an exFAT drive).

### When the stable folder changes

Nothing is moved, copied or deleted. The versions you built before stay in the old folder, and **so
does their data**, in `<old folder>\DiffusionNexus-data`. The database and the settings are the same
everywhere, but the first version in the new folder starts with no Canvas images of its own and
without LoRA sort's custom mappings. The script says at its end where the old ones are:

- For the folder the Start Menu entry opened until then, with the build that moves the entry. It says it
  also when the new folder has images or other mappings of its own, as it does when you change back.
- For `E:\StableVersion`, with every build, for as long as the new folder has none of its own.

What to do with them:

- **The mappings:** close DiffusionNexus and copy `mappings.xml` from `<old folder>\DiffusionNexus` to
  `<new folder>\DiffusionNexus`, next to the app and not into the data folder. The next build shares
  it from there. If both folders have such a file, each folder's versions keep their own.
- **The images:** you can leave them where they are. The Generation Gallery still shows them from
  `<old folder>\DiffusionNexus\outputs`, as long as that link and the version folder it opens are
  there. To move them, move everything in `<old folder>\DiffusionNexus-data\outputs` to
  `<new folder>\DiffusionNexus-data\outputs`, with the `.favorites.json` that holds your favorites
  (do not overwrite one that is there already). The gallery keeps its tags and your own SFW/NSFW
  ratings by the path of a file, so moved images lose those.
- **A taskbar pin** made before still opens the version in the old folder. Unpin it and pin the Start
  Menu entry again.

Delete the old folder only when you have what you want from its `DiffusionNexus-data`.

**Do not move or copy the stable folder itself.** The links in it keep the path they were made with, so the
app would save images and mappings in the old place while a build starts new ones in the new one. The script
refuses such a folder before it builds or changes anything, and says how to go on: move it back (or, if the
old folder is still there, set the stable folder back to that one), or set an empty folder and copy
`DiffusionNexus-data` into it. If not all images are in both folders, it says how many are missing and
where they are; copy those too before you delete either folder. It lists the `mappings.xml` files that are
not the same with their dates, so you can take the newest along. If only one version folder was moved here
from another stable folder, it is enough to move that one out again.

A copy made with the Explorer turns the links into folders. The script names those too: the `DiffusionNexus`
folder where the link belongs, and an `outputs` that is a folder in the current version, stop the build. In
an older version it is a warning at the end. Look for images in them before you delete anything.

### The version

The version is the `Major.Minor.Build` the next release will get, plus the number of commits on
`develop`: `0.13.0.2483`. It is passed to the build only. Nothing is committed or pushed, so the
repo is exactly as it was afterwards. `develop` takes commits only through PRs, and `release.yml`
stamps the revision on `main` the same way, from the run number.

Each new commit on `develop` gets a new number, so it gets a new folder. Building the same commit
twice is refused. Merge something new first. What is missing from such a version is put back, and
nothing is built:

- The `DiffusionNexus` link, when it is gone or leads to a version you deleted. A link to another version
  that is there stays: you went back to that one.
- The Start Menu entry, when it is gone or opens anything but that link. So changing the stable folder and
  changing it back works without a new commit. `-NoShortcut` leaves the entry alone.
- The version's `outputs` link, when it is gone, or the shared folder it leads to is.

A version whose folder or exe you deleted is built again.

### What it refuses

- **Another branch.** The stable folder only ever holds merged code. To try a branch's build, give
  it a folder of its own with `-InstallDir` (below).
- **Uncommitted or untracked files.** A build has to match a commit on `develop`.
- **A `develop` that is ahead of or behind origin.** Behind: `git pull`. Ahead: those commits never
  went through a PR, and their count would later belong to another commit.
- **A shallow clone.** Its commit count is not the real one. `git fetch --unshallow`.
- **A folder that is not ours.** Every folder the script publishes into gets a
  `diffusionnexus-install.json` marker. Nothing is ever deleted from a folder without one.
- **A version to be built again that holds files of yours**: a half-built one somebody started by hand, or one
  whose exe is gone. Its folder has to be cleaned first, so the script looks for what the app is known to
  keep beside its exe, names it and stops: images in a real `outputs` folder, a `mappings.xml` that is not
  the shared one (the current version's becomes the shared one instead), and a portable database
  (`Diffusion_Nexus-core.db*`). Anything else in that folder is deleted.
- **An empty `-InstallDir`.** It is no stable build.

### A running DiffusionNexus

It is not closed, because it may be in the middle of a download or a generation. The script says
at the end what it found:

- **Started from the Start Menu** (through `E:\StableVersion\DiffusionNexus`): that link now leads
  to the new version. The app keeps the old version in memory, but files it opens later from beside
  its exe (video, workflows, dictionaries) come from the new folder. Restart it soon.
- **Started from a version folder directly**: it keeps running that version. Restart it for the
  new one.

A one-off build into a folder DiffusionNexus is running from refuses to start until you close it.

### Your data

The database and the settings are in `%LocalAppData%\DiffusionNexus`, so every version uses the
same ones. Two things the app writes next to its exe are shared through
`E:\StableVersion\DiffusionNexus-data`:

- **`outputs`**: the images Diffusion Canvas saves. Each version folder has an `outputs` junction
  to `DiffusionNexus-data\outputs`, and older versions keep theirs, so an old version started by
  hand for a rollback still saves into the shared folder. Deleting an old version folder deletes
  the junction, not your images (the tests check this in PowerShell 7 and Windows PowerShell 5.1).
- **`mappings.xml`**: LoRA sort's custom tag mappings. A file link needs admin rights, so this is a
  hard link: one file under two names. The new version starts with what the current one has, and
  from then on a save in either is seen by both. If you deleted all mappings in the current
  version, the new one starts without them too. If there is no current version to ask (the
  `DiffusionNexus` link is missing or its folder was deleted), the new one gets the shared file.

Start the app from the Start Menu or through `E:\StableVersion\DiffusionNexus`. Diffusion Canvas
registers its outputs folder in the Generation Gallery by the path the app was started from, so a
version folder started directly registers a second entry.

### build.cmd and the wait at the end

A `build.cmd` double-clicked in Explorer waits for a key when it ends, so the window stays
readable. Started from PowerShell, Git Bash, an open Command Prompt or a task, it only waits after a
failure. Another file manager is not Explorer, so a double click there closes the window after a
good build. Set `DIFFUSIONNEXUS_BUILD_PAUSE=never` for a caller that must never wait, or `=always`
to force the wait.

### Parameters

| Parameter | What it does |
|---|---|
| `-InstallDir <path>` | A one-off build into a folder of your own, from any branch. Stamped `<props version>-oneoff.g<commit>`. Must be outside the repo and the stable root. No shortcut is written and the current link does not move. It keeps its Canvas outputs in its own folder (`-Clean` deletes them with the rest) and gets a copy of the stable `mappings.xml`, so unmerged code never touches the stable versions' data. |
| `-Clean` | With `-InstallDir`: wipe that folder first (only if it carries the marker). Everything in it goes, also a portable database. |
| `-SkipTests` | Skip the test run (for when you just ran it). |
| `-NoShortcut` | Leave the Start Menu shortcut as it is. |

```powershell
.\Scripts\build.cmd                                                  # the next stable version
.\Scripts\build.cmd -InstallDir C:\Builds\DiffusionNexus-test -SkipTests   # try this branch
```

### What it does not do

It does not regenerate the third-party notices (CI checks on every PR that the committed ones are
current), stage the GPL corresponding source, or make a zip. Those are for a release you hand out,
which is `publish.ps1`.

## Releases

A merge from `develop` into `main` is a release. Nothing else to do: no version to type, no tag to
push. `.github/workflows/release.yml` then:

1. Takes the last release tag (the highest `vX.Y.Z`) and the commit subjects since it. A `feat:`
   among them raises the middle number (`v0.12.0` → `0.13.0`), anything else the third
   (`v0.12.0` → `0.12.1`). Nothing new since the tag means no release. A squash or rebase
   merge is refused: it drops those subjects, so merge with **Create a merge commit**.
2. Builds the zip with `publish.ps1`, the fourth part being the run number (`0.13.0.57`).
3. Tags the merge commit `v0.13.0` and publishes a GitHub Release with the zip and the merged PRs
   as its notes. A failed build leaves no tag, so a re-run gets the same version.

`build.ps1` uses the same function (`Get-ReleaseVersion` in `_common.ps1`), so a stable build of
`develop` carries the `Major.Minor.Build` that code will ship as. Only the fourth part differs: the
commit count there, the run number in a release. A commit message never raises the first
number. For that, or any other jump, raise `<Version>` in `Directory.Build.props` in a PR: it is
the lowest version the next release may have.
