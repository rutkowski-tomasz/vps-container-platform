using System.Text.Json;

namespace Adjutant.Node;

public sealed record Detected(string Name, string? Dockerfile, int? Port, string? OutputDir = null);

/// <summary>
/// Works out how to build a source tree. Produces small multi-stage Dockerfiles with cache mounts, so there
/// is no builder image to download and a dependency-only change stays cached.
/// </summary>
public static class Detect
{
    public static Detected Inspect(string dir, BuildSpec spec)
    {
        bool Has(string f) => File.Exists(Path.Combine(dir, f));
        if (spec.Mode == BuildMode.Dockerfile || spec.Mode == BuildMode.Auto && spec.Dockerfile is not null || spec.Mode == BuildMode.Auto && Has("Dockerfile"))
        {
            var file = spec.Dockerfile ?? "Dockerfile";
            if (!File.Exists(Files.Under(dir, file))) throw new Refusal($"No {file} in the source. Set build.dockerfile, or build.mode to auto.");
            return new("Dockerfile", null, ExposedPort(File.ReadLines(Files.Under(dir, file))), spec.OutputDir);
        }
        if (Has("package.json")) return Node(dir, spec, Has);
        if (Directory.EnumerateFiles(dir, "*.csproj").FirstOrDefault() is { } csproj) return DotNet(dir, csproj, spec);
        if (Directory.EnumerateFiles(dir, "*.sln*").Any() && Directory.EnumerateFiles(dir, "*.csproj", SearchOption.AllDirectories).FirstOrDefault(IsWebProject) is { } web) return DotNet(dir, web, spec);
        if (Has("go.mod")) return new("Go", $"""
            FROM golang:1-alpine AS build
            WORKDIR /src
            COPY go.* ./
            RUN --mount=type=cache,target=/go/pkg/mod go mod download
            COPY . .
            RUN --mount=type=cache,target=/go/pkg/mod --mount=type=cache,target=/root/.cache/go-build CGO_ENABLED=0 {spec.BuildCommand ?? $"go build -ldflags='-s -w' -o /app {GoMain(dir)}"}
            FROM gcr.io/distroless/static-debian12:nonroot
            COPY --from=build /app /app
            EXPOSE 8080
            ENV PORT=8080
            {Start(spec, "[\"/app\"]")}
            """, 8080);
        if (Has("Cargo.toml")) return new("Rust", $"""
            FROM rust:1-alpine AS build
            RUN apk add --no-cache musl-dev
            WORKDIR /src
            COPY . .
            RUN --mount=type=cache,target=/usr/local/cargo/registry --mount=type=cache,target=/src/target {spec.BuildCommand ?? "cargo build --release"} && mkdir /out && find target/release -maxdepth 1 -type f -perm -111 -exec cp -t /out {"{}"} + && mv "$(ls /out/* | head -1)" /app
            FROM alpine:3
            COPY --from=build /app /app
            EXPOSE 8080
            ENV PORT=8080
            {Start(spec, "[\"/app\"]")}
            """, 8080);
        if (Has("requirements.txt") || Has("pyproject.toml") || Has("uv.lock")) return Python(dir, spec, Has);
        if (Has("composer.json") || Has("index.php")) return new("PHP", $"""
            FROM dunglas/frankenphp:1-php8.4-alpine
            RUN install-php-extensions pdo_mysql pdo_pgsql intl zip opcache @composer
            WORKDIR /app
            COPY . .
            {(Has("composer.json") ? "RUN composer install --no-dev --optimize-autoloader --no-interaction" : "")}
            ENV SERVER_NAME=:8080 PORT=8080 SERVER_ROOT={(Directory.Exists(Path.Combine(dir, "public")) ? "public/" : ".")}
            EXPOSE 8080
            """, 8080);
        if (Has("index.html") || spec.Mode == BuildMode.Static)
        {
            var root = spec.OutputDir?.Trim('/') ?? ".";
            return new("Static files", $"FROM scratch\nCOPY {(root == "." ? "." : root)} /\n", null, "/");
        }
        throw new Refusal("Could not tell how to build this. Add a Dockerfile, or set build.outputDir for static files. Recognised: package.json, *.csproj, go.mod, Cargo.toml, requirements.txt, pyproject.toml, composer.json, index.html.");
    }

    private static int? ExposedPort(IEnumerable<string> lines) =>
        lines.Select(l => l.Trim()).Where(l => l.StartsWith("EXPOSE ", StringComparison.OrdinalIgnoreCase)).Select(l => int.TryParse(l[7..].Trim().Split(' ', '/')[0], out var p) ? p : (int?)null).LastOrDefault(p => p is not null);

    private static string Start(BuildSpec spec, string fallback) => spec.StartCommand is { Length: > 0 } s ? $"CMD {JsonArray(["/bin/sh", "-c", s])}" : $"CMD {fallback}";
    private static string JsonArray(string[] a) => J.Write(a, J.Wire.StringArray);

    private static string GoMain(string dir) =>
        File.Exists(Path.Combine(dir, "main.go")) ? "." : Directory.Exists(Path.Combine(dir, "cmd")) && Directory.GetDirectories(Path.Combine(dir, "cmd")).FirstOrDefault() is { } d ? "./cmd/" + Path.GetFileName(d) : ".";

    private static bool IsWebProject(string csproj) => File.ReadAllText(csproj).Contains("Microsoft.NET.Sdk.Web", StringComparison.Ordinal);

    private static Detected DotNet(string dir, string csproj, BuildSpec spec)
    {
        var text = File.ReadAllText(csproj);
        var i = text.IndexOf("<TargetFramework>net", StringComparison.Ordinal);
        var version = i < 0 ? "10.0" : text[(i + 20)..].Split('<')[0];
        var project = Path.GetRelativePath(dir, csproj);
        var web = IsWebProject(csproj);
        var dll = Path.GetFileNameWithoutExtension(csproj);
        var at = text.IndexOf("<AssemblyName>", StringComparison.Ordinal);
        if (at >= 0) dll = text[(at + 14)..].Split('<')[0];
        return new($".NET {version}", $"""
            FROM mcr.microsoft.com/dotnet/sdk:{version} AS build
            WORKDIR /src
            COPY . .
            RUN --mount=type=cache,target=/root/.nuget/packages {spec.BuildCommand ?? $"dotnet publish {project} -c Release -o /out"}
            FROM mcr.microsoft.com/dotnet/{(web ? "aspnet" : "runtime")}:{version}-alpine
            WORKDIR /app
            COPY --from=build /out .
            ENV ASPNETCORE_HTTP_PORTS=8080 PORT=8080 DOTNET_gcServer=0 DOTNET_GCConserveMemory=5
            EXPOSE 8080
            USER $APP_UID
            {Start(spec, JsonArray(["dotnet", dll + ".dll"]))}
            """, web ? 8080 : null);
    }

    private static Detected Python(string dir, BuildSpec spec, Func<string, bool> has)
    {
        var deps = string.Join('\n', new[] { "requirements.txt", "pyproject.toml" }.Where(has).Select(f => File.ReadAllText(Path.Combine(dir, f)))).ToLowerInvariant();
        var module = has("main.py") ? "main" : has("app.py") ? "app" : has("app/main.py") ? "app.main" : "main";
        var start = deps.Contains("fastapi") || deps.Contains("uvicorn") ? $"uvicorn {module}:app --host 0.0.0.0 --port $PORT"
            : deps.Contains("django") ? $"gunicorn $(ls -d */wsgi.py | head -1 | xargs dirname).wsgi --bind 0.0.0.0:$PORT"
            : deps.Contains("flask") ? $"gunicorn {module}:app --bind 0.0.0.0:$PORT" : $"python {module.Replace('.', '/')}.py";
        var extra = start.StartsWith("gunicorn", StringComparison.Ordinal) && !deps.Contains("gunicorn") ? " && uv pip install --system gunicorn" : start.StartsWith("uvicorn", StringComparison.Ordinal) && !deps.Contains("uvicorn") ? " && uv pip install --system uvicorn" : "";
        var install = spec.InstallCommand ?? (has("requirements.txt") ? "uv pip install --system -r requirements.txt" : "uv pip install --system .");
        return new("Python", $"""
            FROM python:3.13-slim
            COPY --from=ghcr.io/astral-sh/uv:latest /uv /bin/uv
            WORKDIR /app
            COPY . .
            RUN --mount=type=cache,target=/root/.cache/uv {install}{extra}
            {(spec.BuildCommand is { } b ? "RUN " + b : "")}
            ENV PORT=8000 PYTHONUNBUFFERED=1
            EXPOSE 8000
            CMD {JsonArray(["/bin/sh", "-c", "exec " + (spec.StartCommand ?? start)])}
            """, 8000);
    }

    private static Detected Node(string dir, BuildSpec spec, Func<string, bool> has)
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(dir, "package.json")), new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
        var root = doc.RootElement;
        bool Dep(string n) => new[] { "dependencies", "devDependencies" }.Any(k => root.TryGetProperty(k, out var d) && d.ValueKind == JsonValueKind.Object && d.TryGetProperty(n, out _));
        string? Script(string n) => root.TryGetProperty("scripts", out var s) && s.TryGetProperty(n, out var v) ? v.GetString() : null;

        var bun = has("bun.lock") || has("bun.lockb");
        var pnpm = has("pnpm-lock.yaml");
        var yarn = has("yarn.lock");
        var (pm, install, cache) = bun ? ("bun", "bun install --frozen-lockfile", "/root/.bun/install/cache")
            : pnpm ? ("pnpm", "corepack enable && pnpm install --frozen-lockfile", "/root/.local/share/pnpm/store")
            : yarn ? ("yarn", "corepack enable && yarn install --frozen-lockfile", "/usr/local/share/.cache/yarn")
            : ("npm", has("package-lock.json") ? "npm ci" : "npm install --no-audit --no-fund", "/root/.npm");
        var image = bun ? "oven/bun:1-alpine" : "node:22-alpine";
        install = spec.InstallCommand ?? install;
        var enable = pnpm || yarn ? "corepack enable && " : "";
        var build = spec.BuildCommand ?? (Script("build") is not null ? $"{enable}{pm} run build" : null);
        var manifests = "package.json" + string.Concat(new[] { "bun.lock", "bun.lockb", "pnpm-lock.yaml", "yarn.lock", "package-lock.json", ".npmrc", "pnpm-workspace.yaml" }.Where(has).Select(f => " " + f));
        var head = $"""
            FROM {image} AS build
            WORKDIR /app
            COPY {manifests} ./
            RUN --mount=type=cache,target={cache} {install}
            COPY . .
            {(build is null ? "" : $"RUN {build}")}
            """;

        // Pure front ends become files on the edge: no container, no memory.
        var framework = Dep("next") ? "Next.js" : Dep("nuxt") ? "Nuxt" : Dep("astro") ? "Astro" : Dep("@sveltejs/kit") ? "SvelteKit" : Dep("@remix-run/node") || Dep("@react-router/node") ? "React Router" : Dep("vite") ? "Vite" : Dep("react-scripts") ? "Create React App" : bun ? "Bun" : "Node.js";
        var server = Script("start") is not null || spec.StartCommand is not null;
        var outDir = spec.OutputDir ?? (spec.StartCommand is not null ? null : framework switch
        {
            "Vite" when !server => "dist",
            "Astro" when !Dep("@astrojs/node") => "dist",
            "Create React App" => "build",
            "Next.js" when ReadAny(dir, "next.config.").Contains("'export'") || ReadAny(dir, "next.config.").Contains("\"export\"") => "out",
            _ => null,
        });
        if (outDir is not null) return new(framework + ", static", $"{head}\nFROM scratch\nCOPY --from=build /app/{outDir.Trim('/')} /\n", null, "/");

        if (framework == "Next.js" && ReadAny(dir, "next.config.").Contains("standalone"))
            return new("Next.js, standalone", $"""
                {head}
                RUN mkdir -p public
                FROM node:22-alpine
                WORKDIR /app
                ENV NODE_ENV=production PORT=3000 HOSTNAME=0.0.0.0
                COPY --from=build /app/.next/standalone ./
                COPY --from=build /app/.next/static ./.next/static
                COPY --from=build /app/public ./public
                USER node
                EXPOSE 3000
                CMD ["node", "server.js"]
                """, 3000);
        var main = root.TryGetProperty("main", out var m) ? m.GetString() : null;
        var entry = framework switch { "Nuxt" => "node .output/server/index.mjs", "SvelteKit" => "node build", "Astro" => "node ./dist/server/entry.mjs", _ => null };
        var start = spec.StartCommand ?? (Script("start") is not null ? $"{enable}{pm} run start" : entry ?? (main is not null ? $"{(bun ? "bun" : "node")} {main}" : new[] { "server.js", "index.js", "src/index.ts", "index.ts" }.Where(has).Select(f => $"{(f.EndsWith("ts", StringComparison.Ordinal) && !bun ? "node --experimental-strip-types" : bun ? "bun" : "node")} {f}").FirstOrDefault()))
            ?? throw new Refusal("package.json has no start script. Add one, or set build.startCommand.");
        return new(framework, $"""
            {head}
            ENV NODE_ENV=production PORT=3000 HOST=0.0.0.0 HOSTNAME=0.0.0.0
            EXPOSE 3000
            CMD {JsonArray(["/bin/sh", "-c", start.Contains("&&") ? start : "exec " + start])}
            """, 3000);
    }

    private static string ReadAny(string dir, string prefix) => Directory.EnumerateFiles(dir, prefix + "*").Select(File.ReadAllText).FirstOrDefault() ?? "";
}
