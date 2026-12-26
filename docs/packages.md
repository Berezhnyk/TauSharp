# Packages

A package brings extensions, skills, prompt templates and themes together. Its extensions are programs that run with your permissions, so install only what you trust.

```sh
tausharp install nuget:My.Package              # or nuget:My.Package@1.2.0
tausharp install npm:@scope/package
tausharp install git:github.com/user/repo@v1   # any git URL, with a tag, branch or commit
tausharp install ./my-package                  # used where it is
tausharp install -l nuget:My.Package           # for this project only
tausharp list
tausharp update --extensions                   # those without a fixed version
tausharp remove nuget:My.Package
tausharp -e nuget:My.Package                   # try it for one run
```

## In the desktop app

**Settings > Extensions > Find more**, or `/extensions`, searches nuget.org for packages made for TauSharp and installs them. It shows who published a package, and asks before it installs one. Packages from git, npm or a folder go into the field below the results. **Installed** lists what you have, with a button when there is a newer version.

nuget.org checks who publishes a package and scans it for viruses, but not what the extension does with your files and sign-ins.

## How they are stored

Packages are listed under `packages` in the settings. Missing ones are downloaded at the start, so a project can name what it needs in `.tausharp/settings.json`. Scripts of packages are never run during installation.

Extensions must be made for TauSharp, in C#. Of packages for pi, the skills, prompt templates and themes work; its TypeScript extensions do not.

## Choose what to use

`tausharp config` turns single resources on and off. In the settings, a package can also be an object:

```json
{
  "packages": [
    "nuget:My.Package",
    { "source": "npm:some-skills", "skills": ["skills/review"], "prompts": [], "themes": ["!themes/pink.json"] }
  ]
}
```

What is left out loads completely; `[]` loads nothing. `!pattern` leaves out matches, `+path` and `-path` turn one file on or off. An entry of the project replaces yours for the same package. With `"autoload": false` it only changes your entry.

## Make one

Use these directories, in a git repository or an npm package:

```text
my-package/
  extensions/   .cs files, .dll files, or a directory per extension
  skills/
  prompts/
  themes/
```

If your files are elsewhere, name them in `tausharp.json`. The keys `tausharp` and `pi` of `package.json` work too.

```json
{ "extensions": ["src/one.cs"], "skills": ["docs/skills"], "prompts": ["commands/*.md", "!commands/draft.md"] }
```

### On nuget.org

For a NuGet package, the assembly in `lib/` is the extension, and its dependencies are downloaded with it. Files for the other directories can be packed next to it:

```xml
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net11.0</TargetFramework>
    <PackageId>My.Package</PackageId>
    <Version>1.0.0</Version>
    <PackageType>TauSharpExtension</PackageType>
    <Description>What it adds to TauSharp, in a sentence or two.</Description>
    <RepositoryUrl>https://github.com/you/my-package</RepositoryUrl>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="TauSharp.Extensibility" Version="0.1.7" PrivateAssets="all" />
    <None Include="skills/**" Pack="true" PackagePath="skills/" />
  </ItemGroup>
</Project>
```

- `PackageType` makes TauSharp find the package. Without it, people can still install it by name.
- `PrivateAssets="all"` matters: TauSharp brings its own copy of that library. Refer to the oldest version that has what you need, because an extension does not load in a TauSharp that is older than that.
- `RepositoryUrl` is shown before someone installs the package, so that they can look at the source code first.
- Leave the name of the assembly the same as `PackageId`.
- Native libraries of dependencies are not unpacked.

Run `dotnet pack -c Release`, try the result with `tausharp -e path/to/folder`, and publish the `.nupkg` with your account on [nuget.org](https://www.nuget.org). It can take a while until the search finds a new package.

### Recommended packages

The desktop app shows the packages of [recommended.json](https://github.com/Berezhnyk/TauSharp/blob/main/docs/recommended.json) above the search. To propose one, open a pull request that adds an entry. Any source that `tausharp install` takes works:

```json
{ "source": "nuget:My.Package", "name": "My package", "description": "What it adds", "by": "you", "url": "https://github.com/you/my-package" }
```
