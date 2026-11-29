# Contributing

Thanks for taking an interest. This is a small project looked after by one person in their spare time, so an answer
can take a few days. Please be kind and patient with each other here.

## Reporting a problem or asking a question

Open an issue on the [Issues page](https://github.com/spooneyryan/jellyfin-plugins/issues). The forms there ask for
what helps most: which plugin and version you have, your Jellyfin version, what the server runs on, and what the
**Diagnostics** part of the plugin's settings page shows.

If you think you have found a security problem, please don't open an issue: [SECURITY.md](SECURITY.md) says how to
report it privately.

## Suggesting a change

For anything bigger than a small fix, open an issue first and describe what you'd like. That saves you from writing
something that doesn't fit.

## Building and testing

You need the .NET 10 SDK. Node.js 22 is optional: with it, the tests also check the web scripts.

    dotnet build jellyfin-plugins.slnx -c Release -p:JellyfinTarget=12
    dotnet test jellyfin-plugins.slnx -c Release -p:JellyfinTarget=12

`-p:JellyfinTarget=12` builds for Jellyfin 12.4, which is what gets released. The tests are run on Windows; a Linux
run is being brought up, and until it passes some tests still assume Windows. [DEVELOPMENT.md](../DEVELOPMENT.md)
explains how the repository is laid out, and each plugin has a `DEVELOPMENT.md` of its own.

To try a plugin in a throwaway Jellyfin on Windows, see [scripts/README.md](../scripts/README.md). The sandbox scripts
refuse to touch an installed server's data.

## Pull requests

- Keep each plugin able to work on its own. Code that more than one plugin needs goes in `kit/`.
- The build treats warnings as errors and the analyzers decide the style, so if it builds and the tests pass, the
  style is fine.
- Add or change a test with the code it covers.
- Keep anything personal out of the files: no real names, e-mail addresses, home folders, tokens or copies of a real
  server's data. Test data is made up, and a test checks for this.
- If you change what people see, update that plugin's `README.md` too.

## License

The project is GPL-3.0-only. By contributing you agree that your contribution is released under the same license.
