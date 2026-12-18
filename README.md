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
demo customers and projects at different stages of the workflow. On the sign-in page, either sign in with a personal
account or (demo installations only) click a demo user — each person sees only their own tasks and projects.
To try the approval flow, choose **Request an account**, then sign in as the demo CEO (Gentian Basha) and approve the
registration under **Administration**.

To start over with fresh demo data, stop the app and delete `src/SafetyElevators.Web/App_Data/`.

```powershell
dotnet test
```

runs the workflow and access tests (49 tests covering the rules below).

## Deploy to Render

The repository contains a `Dockerfile` and a Render Blueprint (`render.yaml`). Render builds the image and runs it;
the app reads Render's `PORT`, trusts its HTTPS proxy and answers health checks on `/healthz`.

The Blueprint is set up for **real use**: a paid `0.5c-512mb` instance ($7/month) with a 1 GB persistent disk mounted at
`/app/data` (database, uploaded documents and cookie-signing keys; Render snapshots it daily), no demo data, no demo
sign-in, and one CEO account to start with.

1. Push this repository to GitHub (or GitLab / Bitbucket).
2. In the [Render dashboard](https://dashboard.render.com) choose **New → Blueprint**, connect the repository and apply
   it (or sync an existing Blueprint). Render creates the `safety-elevators` web service in Frankfurt. A paid instance
   and disk need a payment method on the Render account.
3. In the service's **Environment** tab set `Admin__Email`, `Admin__Name` and `Admin__Password` (at least 10
   characters, letters plus a digit or symbol). On start-up the app creates the CEO account from them; it never
   overwrites an existing account, so a password changed later on the *My account* page stays.
4. Open the service URL and sign in as the CEO. Everyone else registers on the sign-in page and the CEO approves them
   under **Administration**. After the first sign-in the CEO can change the password and `Admin__Password` can be
   removed from Render.

**Demo instead.** For a throw-away demo, use `plan: free` without the `disk:` block, set `Demo__SeedDemoData` and
`Demo__EnableDemoSignIn` to `true` and set a `Demo__AccessCode`. The free service sleeps after 15 minutes without
visitors and its files are wiped on every restart or deploy, so the demo data is re-created each time.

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

## Accounts, roles and access (spec v2, chapter 0)

**Registration → CEO approval → role assignment → access activation.** Every employee registers a personal account
(name, e-mail, phone, password). The account is *Pending CEO approval* and sees nothing until the CEO approves it and
assigns one or more roles. The CEO can later change roles and permissions, deactivate a user (access stops at once,
open tasks move on, history is kept) or reactivate them. Every change is in the audit log.

**Default access is denied.** A user sees and changes a project only if they are its Sales Agent, are a responsible
person on its **Team** tab, or have an open task on it. Holding the same role is not enough. People with *View all
projects* (CEO, Sales Manager by default) see everything. The check runs on the server for every read and every save.

**Who gets a new task.** The project's responsible person for the role → the role's *default responsible* chosen by the
CEO → the only holder of the role → otherwise the task is **UNASSIGNED** and the CEO is alerted to assign it.

The 17 roles of the specification are defined, each with default permissions the CEO can grant or revoke per person:

| Role | Demo user | Default permissions |
|---|---|---|
| CEO | Gentian Basha | All, including user administration (CEO only) |
| Sales Manager | Mira Leka | View all projects, register customers, assign unassigned Sales tasks, reports |
| Sales Agent | Arben Hoxha, Elira Shehu | Register customers and projects (own only) |
| Quotation Specialist | Dritan Kola | See purchase costs and margins, edit the Price Builder |
| Technical Manager, Site Engineer | Klevis Marku (both) | Technical Manager: assign unassigned Technical tasks; Site Engineer: own tasks and projects |
| Legal Specialist | Ana Dervishi | Own tasks and projects |
| Finance Specialist | Besa Gjoni | Receivables, supplier payments, cash position; reports |
| Supply Chain Specialist, Spare Parts Manager | Ilir Prifti (both) | Own tasks and projects |
| Installation Engineer, Certification Coordinator, Maintenance Manager / Coordinator / Technician, Service Manager, Marketing Specialist | — | Defined; their modules arrive in later stages |

A pending demo registration (Erjon Malaj) is waiting in the CEO's Administration panel.

Purchase prices, cost build-ups and margins are removed from everything sent to users without *See purchase costs*;
receivables, supplier payments and the cash position are removed for users without *See financials*.

## Workflow rules implemented

**1 — Registration (Sales).** Customers are checked for duplicates on normalised company name (legal suffixes such as
*sh.p.k.* / *sh.a.* stripped), NIPT, website, e-mail and phone; certain duplicates are blocked, possible ones need
explicit confirmation. A project cannot be submitted for quotation until every mandatory field, every elevator's
technical data and the architectural drawings are in place.

**2 — Quotation.** Hyundai reference, deviations (requirement vs Hyundai's proposal, customer decision), drawing
requests, and the Price Builder: `Selling price = Total cost / (1 − margin %)`.
The Quotation Specialist records costs only; new elevators start at the CEO's default margin (`Workflow:DefaultMarginPct`,
25 %). **The CEO approves every price**: APPROVE, MODIFY (sets the margin) or RETURN FOR COST REVISION (with a comment),
and the task returns automatically to the Quotation Specialist. A revision at a price the CEO already approved, on
unchanged costs, needs no second approval. Revisions are numbered `R00`, `R01`, …

**3 — Client decision.** The Sales Agent sends the quotation and records it with **MARK AS SENT** (recipient, date
sent, method); the follow-up is due 3 working days after the date sent and cannot be closed without an outcome. Every
counteroffer goes to the CEO; the approved price is applied to the next revision. **Decision postponed** keeps the
project active with a re-contact task (it is not a loss). **Lost** requires reason, competitor, information source and
whether the client confirmed the reason (reports keep confirmed and assumed reasons apart); reopening a lost project
archives the loss record instead of deleting it. **Won** needs documentary proof (written confirmation, signed quotation
or PO) and the CEO-approved price of the sent quotation; it locks the commercial terms (v1) and opens Legal and
Technical Manager tasks.

**4 — Final technical verification.** The Technical Manager reviews the accepted quotation, specifications, current
drawings and any site survey, and decides: **A Technically confirmed** (records the verified configuration, approves the
current drawings, notifies Legal), **B Site survey required** (the Site Engineer measures and uploads a report, then the
task returns to the Technical Manager) or **C Technical revision required** (a technical deviation; a price, deadline or
configuration impact needs the CEO's approval). Site measurements are optional otherwise.

**5 — Contract.** Drafts and finals are versioned (*Contract Draft V01*, *Final Contract V02*). Client comments are
**A Standard** (Legal accepts or rejects; a rejection needs the reason) or **B Material** (warranty, liability,
penalties, guarantees, insurance, termination… — the CEO decides). Value, payment terms and deadlines are locked terms:
only a CEO-approved terms version can change them. The contract can be negotiated in parallel, but it is finalized and
signed only after *Technically Verified*. Signing creates the client payment schedule.

**6 — Finance.** An instalment falls due when its trigger happens (signing, before shipment, delivery,
installation — delivery and installation mean *all* elevators) plus its payment term; recording an invoice is
optional. Collection status: not due / due / overdue / partially paid / paid. Overdue payments alert Finance and
escalate to the CEO after 15 days.
- **Production activation** — contract signed + *Technically Verified* → Hyundai 30 % advance task. The client's advance
  is not a gate.
- **Supplier payments** — Finance reviews and requests approval, the **CEO approves** (seeing the client's advance and the
  net cash position after the payment), then Finance records it with the SWIFT reference (confirmation file optional).
  Paying the advance starts production.
- **Hyundai paid 100 %** → the factory may release the goods.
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
| `Admin:Email`, `Admin:Password`, `Admin:Name` | *(empty)* | Creates the first CEO account on start-up if no user has that e-mail. Set them as secrets (`Admin__Email`, `Admin__Password`), not in the file. |
| `Demo:EnableDemoSignIn` | `true` | One-click sign-in as any active demo user, without a password. Turn off for real data. |
| `Demo:AccessCode` | *(empty)* | When set, visitors must enter this code once per browser before they can sign in. Use it on any public URL. |
| `Demo:SeedDemoData` | `true` | Seed demo data into an empty database |
| `Workflow:*` | see file | Default margin, working-day deadlines, VAT, Hyundai advance %, lead time, alert windows |

## Specification v2

`docs/SPEC-V2-ANALYSIS.md` maps the updated specification to this code: architecture, data model, workflow mapping,
gap analysis per chapter, the decisions that need business approval, and the staged roadmap. Stage 1 (accounts,
roles, permissions, project access, task assignment) and the Stage 2 business rules D1–D11 (with the proposed
defaults) are implemented; the rest is planned there.

## Assumptions and limits

- **Personal accounts** use e-mail + password (hashed with ASP.NET Core Identity's hasher; 5 failed attempts lock the
  account for 15 minutes; a role change, deactivation or password change signs the user out within a minute).
  While `Demo:EnableDemoSignIn` is on, anyone who passes the access code can still act as any demo user, including the
  CEO — turn it off before real data goes in. Two-factor sign-in and password-reset e-mails need an e-mail sender
  (see below) and are planned for a later stage.
- **E-mail is not sent.** Quotations are recorded as sent with MARK AS SENT; contract messages are recorded in an outbox
  table and in the project history. Connect an SMTP or Microsoft Graph sender to deliver them.
- **Database schema** is created with `EnsureCreated`. Switch to EF Core migrations before the schema needs to evolve
  with live data.
- Working days skip weekends only; Albanian public holidays are not configured.
