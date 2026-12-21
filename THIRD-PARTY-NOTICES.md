# Third-Party Notices

## ServerSync

BossRules vendors and internalizes ServerSync `valheim-1.0.32-r2`, based on
[blaxxun-boop/ServerSync](https://github.com/blaxxun-boop/ServerSync/tree/c57c2aa54e07cdcc7630d6068699ea781622323e)
commit `c57c2aa54e07cdcc7630d6068699ea781622323e` (MIT-0).
The fixed DLL SHA-256 is `b4228ff5275b02fb5ef3e939fb798b10e4178f84c565cee6dc0373731a653f72`.
It is rebuilt against original Valheim 1.0.32 assemblies, uses the public admin
check, and preserves post-PeerInfo message ordering while avoiding retained
temporary PlayFab work queues.
See `Libs/ServerSync.LICENSE.txt` in the repository (`ServerSync.LICENSE.txt`
in the package). It is not a standalone BepInEx plugin.

## LocalizationManager

BossRules includes a modified source adaptation of
[AzumattDev/LocalizationManager](https://github.com/AzumattDev/LocalizationManager),
version 1.4.0.

LocalizationManager is licensed under the
[MIT No Attribution License (MIT-0)](https://github.com/AzumattDev/LocalizationManager/blob/master/LICENSE.txt).

## YamlDotNet

BossRules merges [YamlDotNet](https://github.com/aaubry/YamlDotNet) into the
distributed assembly.

Copyright (c) 2008, 2009, 2010, 2011, 2012, 2013, 2014 Antoine Aubry and contributors

Permission is hereby granted, free of charge, to any person obtaining a copy of
this software and associated documentation files (the "Software"), to deal in
the Software without restriction, including without limitation the rights to
use, copy, modify, merge, publish, distribute, sublicense, and/or sell copies
of the Software, and to permit persons to whom the Software is furnished to do
so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.
