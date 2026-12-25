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

A NuGet package needs nothing special: the assembly in `lib/` is the extension, and its dependencies are downloaded with it. Files for the other directories can be packed next to it:

```xml
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net11.0</TargetFramework>
    <PackageId>My.Package</PackageId>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="TauSharp.Extensibility" Version="0.1.0" PrivateAssets="all" />
    <None Include="skills/**" Pack="true" PackagePath="skills/" />
  </ItemGroup>
</Project>
```

`PrivateAssets="all"` matters: TauSharp brings its own copy of that library.
