# CLAUDE.md

This file provides guidance to Claude Code (claude.ai/code) when working with code in this repository.

## Installation and Setup

### Prerequisites

Before starting development, ensure you have:

- **Operating System**: Windows 10/11, macOS 10.15+, or Linux (Ubuntu 18.04+)
- **Git**: Version 2.30 or later
- **Available Ports**: 1433, 5672, 6379, 15672, 5341, 7111 (ensure not in use)
- **Memory**: At least 8GB RAM (16GB recommended for smooth Docker operations)

### IDE Setup

Choose one of the following IDEs:

#### Visual Studio Code
- Install from [code.visualstudio.com](https://code.visualstudio.com/)
- **Required Extensions**:
  - C# Dev Kit
  - Docker
  - REST Client (for API testing)
- **Recommended Extensions**:
  - GitLens
  - Thunder Client
  - Entity Framework Core Power Tools

#### Visual Studio 2022 or later
- Install Community, Professional, or Enterprise edition
- **Required Workloads**:
  - ASP.NET and web development
  - .NET desktop development
- **Required Extensions**:
  - Docker Desktop integration

#### JetBrains Rider
- Install from [jetbrains.com/rider](https://www.jetbrains.com/rider/)
- Built-in support for .NET, Docker, and database tools

### .NET 9.0 SDK

1. Install .NET 9.0 SDK from the [official website](https://dotnet.microsoft.com/download/dotnet/9.0)
2. Verify installation:
   ```bash
   dotnet --version
   # Should output: 9.0.xxx
   ```
3. Verify SDK is available:
   ```bash
   dotnet --list-sdks
   # Should include 9.0.xxx
   ```

### Docker Desktop

1. **Install Docker Desktop** from [docker.com/products/docker-desktop](https://www.docker.com/products/docker-desktop)
   - **Windows**: Requires WSL2 enabled
   - **macOS**: Docker Desktop 4.0+ recommended
   - **Linux**: Can use Docker Desktop or Docker Engine + Docker Compose plugin

2. **Docker Compose Included**: Docker Desktop includes Docker Compose v2 built-in (no separate installation needed)

3. **System Requirements**:
   - Windows: WSL2 enabled
   - macOS: Docker Desktop 4.0+
   - Linux: Docker Engine 20.10+

4. **Configuration**:
   - Allocate at least 4GB RAM to Docker (6GB+ recommended)
   - Enable Kubernetes (optional, for advanced scenarios)

5. **Verify installation**:
   ```bash
   docker --version
   docker compose version  # Modern syntax (recommended)
   ```

#### Docker Compose Command Syntax

This project uses **Docker Compose v2** syntax (included with Docker Desktop):

```bash
# Modern syntax (use this)
docker compose up -d
docker compose down
docker compose ps

# Legacy syntax (avoid if possible)
docker-compose up -d
docker-compose down
docker-compose ps
```

#### Linux Alternative (Without Docker Desktop)

If you prefer Docker Engine on Linux:

```bash
# Install Docker Engine
sudo apt update
sudo apt install docker.io

# Install Docker Compose plugin
sudo apt install docker-compose-plugin

# Verify
docker compose version
```

### Repository Setup

1. **Clone the repository**:
   ```bash
   git clone <repository-url>
   cd collateral-appraisal-system-api
   ```

2. **Restore dependencies**:
   ```bash
   dotnet restore collateral-appraisal-system-api.sln
   ```

### Infrastructure Services Setup

The project uses Docker Compose to run required infrastructure services:

1. **Start all services**:
   ```bash
   docker compose up -d
   ```

2. **Services included**:
   - **SQL Server** (port 1433): Main database
     - Username: `sa`
     - Password: `P@ssw0rd`
   - **Redis** (port 6379): Caching layer
   - **RabbitMQ** (ports 5672, 15672): Message broker
     - Username: `admin`
     - Password: `P@ssw0rd`
   - **Seq** (port 5341): Structured logging
     - Username: `admin`
     - Password: `P@ssw0rd`

3. **Verify services are running**:
   ```bash
   docker compose ps
   ```

### Database Setup

1. **Build the database**. The application does **not** migrate on startup — it only verifies the
   schema is current and refuses to boot otherwise. Run the migration tool, which applies EF Core
   migrations for every module (in dependency order) and then the DbUp views, stored procedures
   and one-time data scripts:
   ```bash
   dotnet run --project Database/Database.csproj migrate
   ```
   Do this once after cloning and again whenever you pull migrations or edit a view. Prefer it
   over `dotnet ef database update`, which covers only one module and never applies views.

2. **Verify database connection**:
   - Connect to SQL Server using your preferred tool
   - Server: `localhost,1433`
   - Database: `CollateralAppraisal`
   - Username: `sa`
   - Password: `P@ssw0rd`

### Configuration

The project uses different configuration files for different environments:

- **Development**: `appsettings.Development.json` (pre-configured)
- **Production**: `appsettings.json` (requires actual connection strings)

Default development configuration includes:
- Database: SQL Server on localhost with sa/P@ssw0rd
- Redis: localhost:6379
- RabbitMQ: localhost:5672 with admin/P@ssw0rd

### Build and Run

1. **Build the solution**:
   ```bash
   dotnet build
   ```

2. **Run the application**:
   ```bash
   dotnet run --project Bootstrapper/Api
   ```

3. **Access the application**:
   - API: https://localhost:7111
   - OpenAPI/Swagger: https://localhost:7111/openapi/v1.json (in development)

### Verification Steps

After setup, verify everything works:

1. **Check application startup**:
   ```bash
   curl https://localhost:7111/requests
   # Should return empty array or list of requests
   ```

2. **Access management interfaces**:
   - RabbitMQ Management: http://localhost:15672 (admin/P@ssw0rd)
   - Seq Logging: http://localhost:5341 (admin/P@ssw0rd)

3. **Test API endpoints**:
   ```bash
   # Create a test request
   curl -X POST https://localhost:7111/requests \
     -H "Content-Type: application/json" \
     -d '{"requestDetail": {"amount": 100000, "propertyType": "Residential"}}'
   ```

### Common Issues and Solutions

#### Docker Issues
- **Port conflicts**: Check if ports 1433, 5672, 6379, 15672, 5341 are available
- **Memory issues**: Increase Docker Desktop memory allocation to 6GB+
- **Windows**: Ensure WSL2 is properly configured

#### Database Issues
- **Connection failed**: Verify SQL Server container is running: `docker ps`
- **Migration errors**: Ensure you're running from the project root directory
- **Permission denied**: Try running with elevated privileges

#### Build Issues
- **SDK not found**: Verify .NET 9.0 SDK installation with `dotnet --list-sdks`
- **Package restore fails**: Clear NuGet cache: `dotnet nuget locals all --clear`

#### Runtime Issues
- **Port 7111 in use**: Change port in `launchSettings.json` or kill existing process
- **Authentication errors**: Verify OpenIddict configuration and database migrations

### Development Workflow

Daily development process:

1. **Start infrastructure** (if not running):
   ```bash
   docker compose up -d
   ```

2. **Pull latest changes**:
   ```bash
   git pull origin main
   dotnet restore
   ```

3. **Apply migrations** (required if any new ones exist — the API refuses to start against a
   schema that is behind the code):
   ```bash
   dotnet run --project Database/Database.csproj migrate
   ```

4. **Start development**:
   ```bash
   dotnet run --project Bootstrapper/Api
   ```

5. **Stop infrastructure** (when done):
   ```bash
   docker compose down
   ```

## Common Commands

### Development Setup

```bash
# Start infrastructure services (SQL Server, Redis, RabbitMQ, Seq)
docker compose up -d

# Build the solution
dotnet build

# Run the main API
dotnet run --project Bootstrapper/Api

# Run tests (if any exist)
dotnet test
```

### Database Operations

```bash
# Add new migration for a specific module (writes files only, applies nothing)
dotnet ef migrations add <MigrationName> --project Modules/Request/Request --startup-project Bootstrapper/Api

# Apply everything: EF migrations for all modules, then views/procs/one-time data scripts
dotnet run --project Database/Database.csproj migrate

# Inspect what the tool has applied
dotnet run --project Database/Database.csproj history
```

The application never applies migrations itself. In production the DBA runs a generated plain-SQL
bundle instead of this tool — see `deploy/README.md`.

### Reference data: the app does not seed outside Development

`SeedData:RunSeeders` gates every `IDataSeeder` and **fails closed** — unset means off. It is `true`
only in `appsettings.Development.json`. On a live database the per-key seeders silently re-inserted
rows an admin had deleted, undoing their work on every app-pool recycle, so seeding is now treated as
a fresh-install convenience rather than a production mechanism.

When adding or changing reference data, decide by **who reads the value**:

- **Code reads it by name → ship a script in `Database/Migration/Scripts/`, in the same PR as the
  feature.** Permission codes, activity IDs, pipeline processor names, menu item keys wired to
  frontend route guards. DbUp journals these once per database by filename. Also add it to the C#
  seeder so fresh Development databases still get it — but the script is what reaches UAT/production.
- **Only humans read it → the admin UI owns it. Do not ship it again after go-live.** SLA hours, fee
  ladders, cron schedules, committee thresholds, business hours.

Never "fix" seeded data by editing a seeder and relying on a restart: outside Development it will not
run, and inside Development an already-populated table is usually skipped anyway.

### Project Structure Commands

```bash
# Build specific module
dotnet build Modules/Request/Request

# Clean and rebuild
dotnet clean && dotnet build
```

## Architecture Overview

### Modular Monolith Design

- **Bootstrapper/Api**: Main entry point and configuration
- **Modules/**: Business domains as separate modules
  - **Request**: Core request management with full CRUD operations
  - **Auth**: Authentication with dual OAuth2/Keycloak support
  - **Notification**: Event-driven messaging and notifications
  - **Collateral**: Collateral management (minimal implementation)
- **Shared/**: Cross-cutting concerns and infrastructure

### Technology Stack

- **.NET 9.0** with ASP.NET Core
- **Carter** for minimal API endpoints
- **Entity Framework Core** with SQL Server
- **MediatR** for CQRS pattern
- **MassTransit** + RabbitMQ for messaging
- **Redis** for caching
- **OpenIddict** + Keycloak for authentication
- **Serilog** for structured logging

### Domain-Driven Design Patterns

- **Aggregates**: `Request` aggregate with encapsulated business logic
- **Value Objects**: `RequestDetail`, `Address`, `Contact`, `LoanDetail`, etc.
- **Domain Events**: `RequestCreatedEvent` with automatic dispatch
- **Repositories**: Interface-based with caching decorators
- **CQRS**: Commands for writes, queries for reads

### Key Architectural Patterns

#### Module Registration

Each module follows this pattern:

```csharp
services.AddRequestModule(configuration); // Register services
app.UseRequestModule(); // Configure middleware
```

#### Repository Pattern with Caching

```csharp
services.AddScoped<IRequestRepository, RequestRepository>();
services.Decorate<IRequestRepository, CachedRequestRepository>();
```

#### Carter Endpoints

API endpoints are defined using Carter modules:

```csharp
public class CreateRequestEndpoint : ICarterModule
{
    public void AddRoutes(IEndpointRouteBuilder app) { /* ... */ }
}
```

#### DbContext per Module

- `RequestDbContext` for Request module
- `OpenIddictDbContext` for Auth module
- Each with custom interceptors for auditing and domain events

#### Data access: repository for writes, direct query for reads

1. **Command handlers** load and save through the aggregate's repository only. A repository returns
   aggregate roots, never DTOs.
2. **Query handlers** do not call write-side repository methods. Read with Dapper + views
   (`ISqlConnectionFactory`, `Database/Scripts/Views/`), or EF with `AsNoTracking()` + `Select` into a
   DTO. Loading a tracked aggregate to display one field is the anti-pattern (e.g. `Get*Property`
   handlers calling `GetByIdWithPropertiesAsync`, which loads every property of the appraisal).
3. **Application/domain services** that compute across tables may use the module's DbContext directly,
   but take the aggregate the caller already loaded instead of reloading it.
4. **Never inject another module's DbContext.** Cross-module data goes through integration events or
   that module's contracts/queries.

`AppraisalProperty` has 9 `OwnsOne` details, each with nested `OwnsMany` collections. Owned types are
always loaded with their owner, and `.Include()` cannot exclude them, so any EF query touching
`AppraisalProperty` joins about 21 tables. Use `.AsSplitQuery()` (or project to a DTO): the single-query
form took 18.8 s to compile on SIT. When a query loads collections, `First`/`Take`/`Skip` need a unique
ordering (`.OrderBy(...).ThenBy(x => x.Id)`). Without one, split queries can pair the root row with
another row's children, and nothing fails to tell you.

### Configuration

- **appsettings.json** contains:
  - SQL Server connection string (needs actual values)
  - Redis connection
  - RabbitMQ settings
  - Keycloak realm configuration
  - Serilog logging configuration

### Development Infrastructure

- **docker-compose.yml** provides all required services:
  - SQL Server (port 1433)
  - Redis (port 6379)
  - RabbitMQ (port 5672, management UI 15672)
  - Keycloak (port 8080)
  - Seq logging (port 5341)

### Authentication Strategy

- **OpenIddict**: Self-hosted OAuth2/OpenID Connect server

### Database Schema

- Each module uses its own schema namespace
- Automatic audit fields (`CreatedOn`, `CreatedBy`, `UpdatedOn`, `UpdatedBy`)
- Global conventions applied via `ModelBuilderExtension`

## Important Notes

- The main API project is in `Bootstrapper/Api`
- Each module is self-contained with its own DbContext and migrations
- Domain events are automatically dispatched during save operations
- All repositories use the decorator pattern for caching
- CQRS commands and queries are handled via MediatR
- Integration events flow through MassTransit/RabbitMQ
- Connection strings in appsettings.json need actual values for database access

## Release branches

Process: `docs/deployment/release-process.md`. `main` is the trunk; `release/vX.Y` feeds UAT and PRD.

1. **Main first.** Every change, including a fix for something seen on UAT/PRD, starts from `origin/main`
   and goes to `main` by PR. Work goes to `release/vX.Y` only when the user says it is a **hotfix** or
   explicitly orders it. Never pick a release base on your own; if unsure, ask.
   A hotfix goes to `release/vX.Y` by PR (squash). **In the same task**, cherry-pick it onto a
   branch off `origin/main` with `git cherry-pick -x <sha>` and open a PR to `main`. If a newer
   `release/v*` already exists, port it there too. Report every PR link; the task is not done until
   the ports are open. If the fix does not apply to `main` (or is a release-only revert), add a line
   `No-Port: <reason>` to the release commit message itself; the PR body is dropped by the squash.
   `deploy/Test-ReleasePorts.ps1` (BE repo) checks this: the `release-port-check` Action opens an issue for
   unported fixes, and `Publish.ps1` prints a warning (it still builds) when `vX.Y.Z-rcN` has unported fixes.
   Add `No-Port:` when squash-merging (edit the message); it cannot be added after the merge.
2. Never merge a release branch into `main`, never push to it directly, never create, move or delete
   `v*` tags or `release/*` branches unless the user asks.
3. Before saying a release is ready, run `git cherry -v origin/main origin/release/vX.Y`; any `+` line
   is a fix missing from `main`.
4. A fix on a release branch avoids EF migrations. If one is unavoidable it must be additive and
   idempotent, and keep the same migration name when ported.

## Merging to `main`

`main` accepts **squash merges only** and requires the branch to be **up to date with `main`** (ruleset,
2026-11-05). Details: `docs/deployment/release-process.md` §4.9.

1. Before merging, run `gh pr view <N> --json mergeStateStatus`. `BEHIND` → `gh pr update-branch <N>`,
   wait for CI to pass again, then merge. `DIRTY` → merge `origin/main` into the branch, re-test, push.
2. Merge with `gh pr merge <N> --squash`. Do not pass `--delete-branch` while another PR uses this branch
   as its base; retarget that PR first (`git rebase --onto origin/main <parent> <child>`, `gh pr edit --base main`).
3. One branch per base: never open PRs to both `main` and a `release/*` branch from the same branch.
4. Adding a feature to, or removing one from, a release branch that is already cut follows §4.8 and only
   happens when the user asks.

Every PR body, including one written with the `mattpocock-skills:pr` skill, ends with a `## Deploy notes` section:
what a UAT/PRD deploy must do (DB scripts or migrations, new config keys, IIS settings, data scripts that
delete or overwrite data), or `None`. `deploy/Get-DeployNotes.ps1` (API repo) collects it into `DEPLOY-NOTES.md` in the release zip.

## Claude rules
1. First, think through the problem, read the codebase for relevant files, and write a plan.
2. The plan should have a list of todo items that you can check off as you complete them.
3. Before you begin working, check in with me and I will verify the plan.
4. Then, begin working on the todo items, marking them as complete as you go.
5. Please every step of the way just give me a high-level explanation of what changes you made.
6. Please check through all the code you just wrote and make sure it follows security best practices. make sure there is no sensitive information in the front, and there are no vulnerabilities that can be exploited.
7. Make every task and code change you do as simple as possible. We want to avoid making any massive or complex changes. Every change should impact as little code as possible. Everything is about simplicity.
8. Finally, add a review section to the todo file with a summary of the changes you made and any other relevant information.
9. Please explain the functionality and code you just built out in detail. Walk me through what you changed and how it works. Act like you’re a senior engineer teaching me code.
10. Ask, don't assume. don't hide confusion. surface tradeoffs.
## Agent skills

### Issue tracker

Issues and specs live in GitHub Issues for `immortalgky/collateral-appraisal-system-api`, via the `gh` CLI. See `docs/agents/issue-tracker.md`.

### Triage labels

The five default triage roles: `needs-triage`, `needs-info`, `ready-for-agent`, `ready-for-human`, `wontfix`. See `docs/agents/triage-labels.md`.

### Domain docs

Single-context: one `GLOSSARY.md` and `docs/adr/` at the repo root, created lazily. See `docs/agents/domain.md`.

### Workflow

When to grill, when to open issues, and how the skills fit our subagent/worktree flow. See `docs/agents/workflow.md`.
