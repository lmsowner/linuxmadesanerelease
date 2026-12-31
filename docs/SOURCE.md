# Community Edition source

Download the [Stable tag](https://github.com/lmsowner/linuxmadesanerelease/releases/latest) matching your installed version. VERSION contains the version without the tag's v prefix. A Preview may include changes outside that tag.

Use the SDK in global.json, Linux, Node.js 26, npm, Python 3 and flock. The build restores dependencies, tests and compiles the directory selector, then builds the server and desktop helper. The test command also runs the build.

```bash
./build.sh
./test.sh
LocalAi__DisablePeerListeners=true dotnet run --project src/LinuxMadeSane.Web -c Release --no-build --no-launch-profile -- --urls http://127.0.0.1:5080
```

Run development checks on a disposable, isolated Linux machine as a normal user. Do not point a source build at live configuration or data. Use the [signed installation](INSTALL.md) for host integration.

The [applicable licence](../LICENSE.md) governs source use, changes and redistribution. Keep [third-party notices](../THIRD-PARTY-NOTICES.md). Historical releases retain the permissions and any conversion rights in their own licences.
