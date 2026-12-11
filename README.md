# CsSsg, a C# (formerly-)static site generator

## Requirements:
- .NET 10
- PostgreSQL 18+ (server-side UUIDv7 support for slug conflict resolution)

## Usage:
- Apply migration(s) in CsSsg.Src/Sql/Postgres/*
- `./launch-dev-server.sh`
- Browse 127.0.0.1:8888 or use the REST+JSON API
- OpenAPI document for the JSON API (development only): http://127.0.0.1:8888/openapi/v1.json
- Sign up: http://127.0.0.1:8888/user/signup
- Log in: http://127.0.0.1:8888/user/login

## Testing:
- `dotnet test`
- `./inspect-code.sh` (after a build/test) runs ReSharper InspectCode and writes SARIF and
  text reports to `artifacts/inspectcode/`; only ERROR-level findings fail the run

## TODO:
- implement non-static functionality for static content (media, styling, etc)
- document the rest+json api

## Projects:
- CsSsg.Src: app code
- CsSsg.Test: unit(ish) tests
- CsSsg.ConsoleLoader: a console loader
