[![NuGet](https://img.shields.io/nuget/v/LibGGPK3.LibBundledGGPK3)](https://www.nuget.org/packages?q=LibGGPK3)

## Overview
A cross-platfrom library for working with Content.ggpk from the game Path of Exile.  
Rewrite of: https://github.com/aianlinb/LibGGPK2

## Notice
- Unauthorized modification, redistribution, or commercial use without open-source is prohibited. Please contact the author if needed.  
- Projects in this repository may not be fully thread-safe.  
Exercise caution when processing a single ggpk file from multiple threads.  
- Updates do not guarantee forward compatibility.  
Please review the commit history carefully and verify that your project continues to function as expected before upgrading to a new version.

# LibGGPK3
Handles the Content.ggpk

# LibBundle3
Handles the *.bundle.bin files in the Bundles2 directory  
For Steam/Epic users

# LibBundledGGPK3
Combination of LibGGPK3 and LibBundle3  
Handle both Content.ggpk and the bundle files in it  
For Standalone-Client users

# Official standalone-client loose bundle patches
For standalone-client `Content.ggpk` patches, the bundled index remains in `Content.ggpk` while modified bundles are written under `Bundles2/LibGGPK3/`. The patch state is stored under `%APPDATA%/LibGGPK3/OfficialLooseBundlePatch/` and is required for rollback.

Multiple patch operations can be layered while the embedded index remains at the same game version: each `ApplyZip`/`ApplyFile` call is its own transaction, and `Restore()` always returns everything to the state captured before the *first* layer. Each operation is transactional: a failed operation restores the embedded index and all loose bundles to their state before that operation (i.e. to the previous layer, not necessarily to the original). If the embedded index changes because the game updates, `Restore()` refuses (throws `OfficialLooseBundlePatchOutdatedException`) rather than risk reverting a newer index; call `OfficialLooseBundlePatch.DiscardState()` instead to drop the stale patch records (loose bundles + state) without touching the current embedded index.

`PatchBundledGGPK3 <PathToGGPK> <ZipFile>` uses the same loose-bundle transactions. Run `PatchBundledGGPK3 <PathToGGPK> --restore` to restore the state before the first patch layer. For `_.index.bin`, continue using `PatchBundle3`; its behavior is unchanged.

# Examples
Sample programs to realize some simple features of the libraries  
***VisualGGPK3 is not yet completed***