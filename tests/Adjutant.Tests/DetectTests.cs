using Adjutant.Node;

namespace Adjutant.Tests;

public class DetectTests
{
    private static Detected Look(BuildSpec? spec, params (string File, string Text)[] files)
    {
        var dir = Directory.CreateTempSubdirectory("adj-detect-").FullName;
        try
        {
            foreach (var (f, text) in files) { Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(dir, f))!); File.WriteAllText(Path.Combine(dir, f), text); }
            return Detect.Inspect(dir, spec ?? new BuildSpec());
        }
        finally { Directory.Delete(dir, true); }
    }

    private const string Web = "<Project Sdk=\"Microsoft.NET.Sdk.Web\"><PropertyGroup><TargetFramework>net9.0</TargetFramework></PropertyGroup></Project>";

    [Fact] public void A_dockerfile_wins() { var d = Look(null, ("Dockerfile", "FROM x\nEXPOSE 81\nEXPOSE 82/tcp"), ("package.json", "{}")); Assert.Equal(("Dockerfile", 82), (d.Name, d.Port)); Assert.Null(d.Dockerfile); }
    [Fact] public void Npm_app() { var d = Look(null, ("package.json", """{"scripts":{"build":"tsc","start":"node ."}}"""), ("package-lock.json", "{}")); Assert.Contains("npm ci", d.Dockerfile); Assert.Contains("RUN npm run build", d.Dockerfile); Assert.NotNull(d.Port); }
    [Fact] public void Pnpm_app() => Assert.Contains("pnpm install --frozen-lockfile", Look(null, ("package.json", """{"scripts":{"start":"node ."}}"""), ("pnpm-lock.yaml", "")).Dockerfile);
    [Fact] public void Bun_app() => Assert.Contains("FROM oven/bun", Look(null, ("package.json", """{"scripts":{"start":"bun ."}}"""), ("bun.lock", "")).Dockerfile);
    [Fact] public void Vite_front_end_becomes_files() { var d = Look(null, ("package.json", """{"scripts":{"build":"vite build"},"devDependencies":{"vite":"7"}}""")); Assert.Contains("--from=build /app/dist", d.Dockerfile); Assert.Equal("/", d.OutputDir); Assert.Null(d.Port); }
    [Fact] public void Dotnet_web() { var d = Look(null, ("Shop.csproj", Web)); Assert.Equal((".NET 9.0", 8080), (d.Name, d.Port)); Assert.Contains("aspnet:9.0", d.Dockerfile); Assert.Contains("Shop.dll", d.Dockerfile); }
    [Fact] public void Dotnet_solution() => Assert.Contains("src/Shop/Shop.csproj", Look(null, ("Shop.sln", ""), ("src/Lib/Lib.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\" />"), ("src/Shop/Shop.csproj", Web)).Dockerfile);
    [Fact] public void Go_module() => Assert.Contains("-o /app ./cmd/server", Look(null, ("go.mod", "module x"), ("cmd/server/main.go", "")).Dockerfile);
    [Fact] public void Rust_crate() => Assert.Contains("cargo build --release", Look(null, ("Cargo.toml", "")).Dockerfile);
    [Fact] public void Fastapi() => Assert.Contains("uvicorn app:app", Look(null, ("requirements.txt", "fastapi\nuvicorn"), ("app.py", "")).Dockerfile);
    [Fact] public void Django() => Assert.Contains("gunicorn", Look(null, ("requirements.txt", "Django==5"), ("shop/wsgi.py", "")).Dockerfile);
    [Fact] public void Php() => Assert.Contains("SERVER_ROOT=public/", Look(null, ("composer.json", "{}"), ("public/index.php", "")).Dockerfile);
    [Fact] public void Plain_files() => Assert.Equal(".", Look(null, ("index.html", "")).OutputDir);
    [Fact] public void Own_commands_win() { var d = Look(new BuildSpec { InstallCommand = "make deps", BuildCommand = "make", StartCommand = "./run \"x\"" }, ("package.json", "{}")); Assert.Contains("make deps", d.Dockerfile); Assert.Contains("RUN make\n", d.Dockerfile); Assert.Contains("./run", d.Dockerfile); }
    [Fact] public void Nothing_known_is_refused() => Assert.Throws<Refusal>(() => Look(null, ("notes.txt", "")));
    [Fact] public void Dockerfiles_outside_the_source_are_refused() => Assert.Throws<Refusal>(() => Look(new BuildSpec { Dockerfile = "../../etc/passwd" }, ("index.html", "")));

    [Theory]
    [InlineData("ERROR: failed to build: failed to solve: Unavailable: Unavailable: node:22-alpine: failed to authorize: Unavailable: error reading from server: EOF", true)]
    [InlineData("nginx: Get \"https://registry-1.docker.io/v2/\": net/http: TLS handshake timeout", true)]
    [InlineData("nginx: received unexpected HTTP status: 503 Service Unavailable", true)]
    [InlineData("fatal: unable to access 'https://git.test/a.git/': The requested URL returned error: 502", true)]
    [InlineData("nginx: manifest for nginx:nope not found: manifest unknown", false)]
    [InlineData("pull access denied for a, repository does not exist or may require 'docker login'", false)]
    [InlineData("dial tcp 127.0.0.1:9905: connect: connection refused", false)]
    [InlineData("npm ERR! missing script: build", false)]
    public void Only_a_broken_connection_is_tried_again(string error, bool again) => Assert.Equal(again, Hiccup.Is(error));
}
