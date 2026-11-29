Procedural Lens Flares - Real-time HDR lens flare shaders for Kerbal Space Program

v1.0.0 \[public testing release]



Required Mod Dependencies

&#x20;- TUFX + HDR enabled profile



Strongly Recommended Mods

&#x20;- Scatterer (allows for HDR sunflare replacer)

&#x20;- Deferred (Deferred rendering pipeline)

&#x20;- Waterfall + your favorite config (implements HDR engine plumes)

&#x20;- Environmental Visual Enhancements + your favorite config (volumetric clouds)



Compatible Mods

&#x20;- Restock

&#x20;- Any other part mods using stock 'ModuleLight' (lights should be replaced with HDR emissives)



Compatibility Issues (FUTURE SUPPORT PLANNED)

&#x20;- Planet packs (all star sunflares will be replaced with standard sunflare designed for Kerbol if using replace scatterer flare)

&#x20;- Building packs (Kerbal Constructs and similar mods may fail to have pre-baked flares replaced with HDR point lights)



Install Instructions

&#x20;1. Install TUFX and verify that your active profile has HDR enabled

&#x20;2. Open 'GameData' folder inside release

&#x20;3. Paste 'ProceduralLensFlares' folder into your KSP 'GameData' folder

&#x20;4. In flight or map view click the toolbar icon or press 'LeftAlt' + 'F8' and edit settings to your liking!



Known Issues

&#x20;- HDR sunflare may take a while to load if you directly enter tracking station from space centre (FIX IN PROGRESS)

&#x20;- HDR values are suppressed while on Duna with Scatterer (NOT RECOMMENDED WORKAROUND: go into 'StockScattererConfigs' -> 'planetsList.cfg' and changing hasOcean = False to hasOcean = True for Duna - will slightly break Duna's atmo scattering)

&#x20;- Lights may seem too bright (FIX: edit in game light color! HDR emissive light boosting is designed for a range of brightness from traffic on the other side of the road at night bright to soft glows)

&#x20;- Probably more I have not found!



Future Plans

&#x20;- Fix bugs!

&#x20;- Improved documentation for planet, part, and building modders

&#x20;- Directly allow the hook for replacing pre-baked flares to read from other mods in GameData

&#x20;- Multiple star support, with in-game flare editing for each star



Source Code and License

&#x20;- Source code:

&#x20;- License: GNU General Public License v3.0 (GPLv3) — see `LICENSE.txt`



Please enjoy and all feedback is appreciated!

