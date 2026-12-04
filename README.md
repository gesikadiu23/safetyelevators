# Safety Elevators — Operations System

A workflow and management web application for **Safety Elevators** (Hyundai Elevator distributor, Albania).
It covers the full project life cycle from the specification *Safety Elevators Management System*:

> **STATUS → determines the NEXT TASK → determines the OWNER → determines the DEADLINE**

Every status change closes the finished task, opens the next one for the right role with a deadline in working days,
sends an in-app notification and writes a line to the project history. Nobody has to phone around to find out
where a project stands.

## Run it

Requirements: .NET 10 SDK.

```powershell
dotnet run --project src/SafetyElevators.Web --launch-profile http
```

Open http://localhost:5062. The first start creates the SQLite database (`src/SafetyElevators.Web/App_Data/`) and seeds
demo customers and projects at different stages of the workflow. On the sign-in page, choose a person — each role sees
its own tasks.

To start over with fresh demo data, stop the app and delete `src/SafetyElevators.Web/App_Data/`.

```powershell
dotnet test
```

runs the workflow tests (30 tests covering the rules below).

## Deploy to Render

The repository contains a `Dockerfile` and a Render Blueprint (`render.yaml`). Render builds the image and runs it;
the app reads Render's `PORT`, trusts its HTTPS proxy and answers health checks on `/healthz`.

1. Push this repository to GitHub (or GitLab / Bitbucket).
2. In the [Render dashboard](https://dashboard.render.com) choose **New → Blueprint**, connect the repository and apply
   it. Render creates the `safety-elevators` web service in Frankfurt.
3. Open the service's **Environment** tab and copy the generated `Demo__AccessCode` (or replace it with your own long
   code). Give it to the people who should try the demo.
4. Open the service URL (`https://safety-elevators-….onrender.com`), enter the access code and pick a user.

**Free vs paid.** The Blueprint uses the **free** plan: the service sleeps after 15 minutes without visitors (the
first request then takes about a minute) and its files are wiped on every restart or deploy, so the demo data is
re-created each time. To keep data, switch to a paid plan with a persistent disk — the commented `plan: starter` and
`disk:` lines in `render.yaml` mount one at `/app/data`, where the database, uploads and keys are stored.

To try the container locally:

```powershell
docker build -t safety-elevators .
docker run --rm -p 10000:10000 -e PORT=10000 -e Demo__AccessCode=choose-a-code -v safety-elevators-data:/app/data safety-elevators
```

Then open http://localhost:10000.

## Solution layout

| Project | What it contains |
|---|---|
| `src/SafetyElevators.Core` | Domain model (`Domain/`), EF Core `AppDbContext` + demo seeder (`Data/`), and the workflow engine (`Services/`). No web dependencies. |
| `src/SafetyElevators.Web` | ASP.NET Core Blazor Web App (interactive server). Pages in `Components/Pages`, one tab component per phase in `Components/Pages/ProjectTabs`. |
| `tests/SafetyElevators.Tests` | xUnit tests that drive the real workflow engine on in-memory SQLite with a fixed clock. |

All business rules live in `WorkflowService` (split by phase: `Registration`, `Quotation`, `Approvals`, `ClientDecision`,
`Technical`, `Contract`, `Finance`). The UI only calls its methods; each method checks the actor's role and the
project's status and throws `WorkflowException` with a list of messages when something is missing.

## Roles

| Role | Demo user | Works on |
|---|---|---|
| Sales agent | Arben Hoxha, Elira Shehu | Customers, project registration, sending quotations, follow-ups, Won/Lost forms, deviation decisions with the client |
| Quotation specialist | Dritan Kola | Hyundai registration, deviations, drawings, Price Builder, quotation revisions |
| Commercial manager | Mira Leka | Margin approvals 20–25 %, counteroffers |
| CEO | Gentian Basha | Margins below 20 %, contract term changes, material contract clauses, overdue escalations |
| Legal | Ana Dervishi | Contract drafts, client comments (A/B/C), signatures |
| Engineer | Klevis Marku | Site measurement, final drawings, *Technically Verified* gate |
| Finance | Besa Gjoni | Invoices, collections, Hyundai advance and balance payments |
| Production | Ilir Prifti | Production progress, factory release, delivery, installation |

Cost build-ups (Hyundai price, freight, margin) are hidden from sales agents.

## Workflow rules implemented

**1 — Registration (Sales).** Customers are checked for duplicates on normalised company name (legal suffixes such as
*sh.p.k.* / *sh.a.* stripped), NIPT, website, e-mail and phone; certain duplicates are blocked, possible ones need
explicit confirmation. A project cannot be submitted for quotation until every mandatory field, every elevator's
technical data and the architectural drawings are in place.

**2 — Quotation.** Hyundai reference, deviations (requirement vs Hyundai's proposal, customer decision), drawing
requests, and the Price Builder: `Selling price = Total cost / (1 − margin %)`.
Approval levels: ≥ 25 % standard (no approval), 20–25 % Commercial Manager, < 20 % CEO. APPROVE / REJECT / MODIFY with
comments; the task returns automatically to the quotation specialist. Revisions are numbered `R00`, `R01`, …

**3 — Client decision.** Sending a quotation opens a follow-up 3 working days later; a follow-up cannot be closed without
an outcome. Counteroffers go through approval. **Lost** requires reason, competitor, information source and whether the
client confirmed the reason (reports keep confirmed and assumed reasons apart). *Postponed* creates a re-contact task.
**Won** records final value and terms, locks the commercial terms (v1) and opens Legal and Engineer tasks.

**4 — Technical verification.** Site measurement against the quotation data, final drawing approval, and resolution of
any execution-stage deviation. A deviation with a price impact blocks verification until it is approved.

**5 — Contract.** Drafts and finals are versioned (*Contract Draft V01*, *Final Contract V02*). Client comments are
classified A (editorial), B (legal/clause, Legal decides or escalates) and C (commercial — terms are locked, only a
CEO-approved terms version can change them). Signing creates the client payment schedule.

**6 — Finance.** Instalments are invoiced when their trigger happens (signing, before shipment, delivery,
installation). Collection status: not due / due / overdue / partially paid / paid. Overdue payments alert Finance and
escalate to the CEO after 15 days.
- **Gate #1** — client advance confirmed → Hyundai 30 % advance task (also waits for *Technically Verified*, see
  assumptions) → paying it starts production.
- **Gate #2** — Hyundai paid 100 % → the factory may release the goods.
The ledger shows client → Safety vs Safety → Hyundai and the net cash position for each project.

**7 — Production.** ~60 days from the Hyundai advance; production started → in production → balance payment requested →
ready for shipment → shipped → delivered → installed. Alerts fire when completion is near.

An hourly background job (`AlertBackgroundService`) raises overdue-task, overdue-payment, escalation and
near-completion alerts.

## Configuration

`appsettings.json`:

| Key | Default | Meaning |
|---|---|---|
| `Storage:DataPath` | `App_Data` | Folder for everything the app writes: SQLite database, `uploads/`, cookie-signing `keys/` |
| `ConnectionStrings:Default` | `Data Source=safety-elevators.db` | SQLite file (relative paths are inside the data folder) |
| `Demo:EnableDemoSignIn` | `true` | One-click sign-in as any demo user |
| `Demo:AccessCode` | *(empty)* | When set, visitors must enter this code once per browser before they can sign in. Use it on any public URL. |
| `Demo:SeedDemoData` | `true` | Seed demo data into an empty database |
| `Workflow:*` | see file | Margin thresholds, working-day deadlines, VAT, Hyundai advance %, lead time, alert windows |

## Assumptions and limits

- **Hyundai advance waits for technical verification** as well as for the client's advance, so production is never
  ordered on unverified dimensions. Set `Workflow:RequireTechnicalVerificationBeforeHyundaiAdvance` to `false` to
  release it on Gate #1 alone.
- **Sign-in is a demo.** Anyone who passes the access code can act as any user, including the CEO. Replace the demo
  sign-in with real identity (e.g. Microsoft Entra ID) before real data goes in; roles come from the `Users` table.
- **E-mail is not sent.** Messages "sent through the system" are recorded in an outbox table and in the project history;
  connect an SMTP or Microsoft Graph sender to deliver them.
- **Database schema** is created with `EnsureCreated`. Switch to EF Core migrations before the schema needs to evolve
  with live data.
- Working days skip weekends only; Albanian public holidays are not configured.
