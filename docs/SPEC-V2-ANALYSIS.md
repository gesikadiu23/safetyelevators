# Safety Elevators Management System — specification v2 analysis

This document answers section 21 ("Development deliverables") of the master instructions in
*SAFETY ELEVATORS MANAGEMENT SYSTEM (v2)*. It compares the updated specification (chapters 0–11 plus the master
instructions) with the application in this repository and states what was built, what is planned, and which business
decisions need approval before the next stage.

| | |
|---|---|
| Specification | Master instructions §1–22 + functional chapters 0–11 |
| Code baseline | Spec v1 application (registration → quotation → client decision → technical → contract → finance → production) |
| Built | **Stage 1 foundation**: personal accounts, CEO approval, 17 roles, permissions, default-deny project access, automatic task assignment with UNASSIGNED handling, task/project transfer, audit log, confidentiality fixes. **Stage 2 business rules D1–D11** with the proposed defaults (approved 9 Dec 2026) |
| Tests | 49 automated tests (`dotnet test`): 13 for Stage 1, 13 for D1–D11, a report smoke test, the rest from v1 (updated to the new rules) |

Contents:
[1 Decisions needing approval](#1-decisions-needing-business-approval) ·
[2 Architecture](#2-system-architecture) ·
[3 Database](#3-database-design) ·
[4 Workflow & authorization](#4-workflow-and-authorization-mapping) ·
[5 UI structure](#5-user-interface-structure) ·
[6 KPI framework](#6-analytics-and-kpi-framework) ·
[7 Gap analysis](#7-requirements-gap-analysis) ·
[8 Roadmap](#8-development-roadmap) ·
[9 Implementation & test plan](#9-implementation-and-test-plan)

---

## 1. Decisions needing business approval

The master instructions say not to invent or silently change business-critical rules. Where the specification is
contradictory or incomplete, the table gives the proposed default. **Applied** means the default is in the code:
Stage 1 decisions, and D1–D11, whose proposed defaults were approved on 9 Dec 2026. Everything else waits for approval
before it is built.

### 1.1 Changes to rules that the current application enforces

| # | Topic | Specification v2 | Application before Stage 2 | Proposed default | State |
|---|---|---|---|---|---|
| D1 | **Price approval** | Ch 2: the CEO approves the final price of *every* quotation; default margin 25 % set by the CEO; the Quotation Specialist cannot change margin or price | Margin ≥ 25 % needs no approval; below 25 % the CEO approves (the Commercial Manager level was removed because that role no longer exists) | CEO approves every price; routing table configurable so a threshold can be re-introduced later | **Applied.** Every quotation waits for the CEO; the QS records costs only (margin read-only; new elevators start at the CEO default margin, `Workflow:DefaultMarginPct`); REJECT = RETURN FOR COST REVISION; a revision at an already approved price on unchanged costs needs no second approval. The configurable routing table is not built — the CEO is the only approver |
| D2 | **Client advance before Hyundai advance (Gate #1)** | Ch 6 no longer requires the client's advance before the Hyundai advance; supplier payments need CEO approval instead | Hyundai advance task opens only after the client's advance is confirmed | Remove the hard block; show the client's advance status and the cash-flow forecast inside the CEO's payment approval | **Applied.** The Hyundai advance opens when the contract is signed and the project is technically verified; the CEO's payment approval shows the client advance and the net cash position after the payment (the cash-flow forecast comes with M5) |
| D3 | **CEO approval of supplier payments** | Ch 6.11: REVIEW SUPPLIER PAYMENT (Finance) → APPROVE SUPPLIER PAYMENT (CEO) → bank | Finance records Hyundai payments directly | All Hyundai payments need CEO approval; other suppliers above a configurable threshold (default 0 = all) | **Applied** to the Hyundai advance and balance: Finance requests, CEO approves / modifies the amount / rejects (permission *Approve supplier payments*), Finance records up to the approved amount. Other suppliers do not exist in the application yet; the threshold comes with them |
| D4 | **Technical verification** | Ch 4: the Technical Manager confirms from existing data; a site visit only when needed (site survey moved to Ch 1) | Engineer must record a site measurement for every elevator, a report and a final drawing | TM decides A confirmed / B site survey required / C technical revision; measurements move to the Ch 1 site survey | **Applied.** A records the verified configuration (accepted quotation, elevators, drawing revisions), approves the current drawings and notifies Legal; B opens a site survey for the Site Engineer (measurements + report) that returns the task to the TM; C uses the technical revision (deviation) process, with CEO approval of any price / deadline / configuration impact. Site measurements are optional. The Ch 1 survey *before* quotation is M2 |
| D5 | **Technical gate** | Ch 5 / 6.10: contract finalization and production activation both require *Technically Verified* | Only the Hyundai advance waits for it (setting) | Block both; remove the setting | **Applied.** CONTRACT AGREED and signing need *Technically Verified*; the Hyundai advance needs signed + verified; the setting was removed |
| D6 | **Decision postponed** | Ch 3: DECISION POSTPONED is not a loss; the project stays active | *Postponed* is recorded as a loss outcome with a re-contact task | Separate active status with a re-contact date; "project postponed" stays a loss reason with a warning | **Applied.** Follow-up outcome E *Decision postponed* → status DECISION POSTPONED with a re-contact task; resume follow-up or postpone again; the loss form warns when *Project postponed* is chosen. Reopening a lost project archives the loss record (kept, excluded from loss reports) |
| D7 | **Won needs proof** | Ch 3: documentary proof is mandatory; accepted price must equal the approved price | Won form without proof document | Proof upload mandatory; price checked against the last approved version | **Applied.** Written confirmation, signed quotation or PO is mandatory; the accepted quotation must be the current sent revision and the value its CEO-approved price (±€1), otherwise the user is sent to the counteroffer route |
| D8 | **Quotation sent** | Ch 3: QUOTATION SENT only after delivery is confirmed, or MARK AS SENT with recipient/date/method | "Send through the system" writes to an outbox that is never delivered but sets QUOTATION SENT | MARK AS SENT until a real e-mail sender exists | **Applied.** Recipient, date sent (not in the future, not before release) and method; the follow-up is due 3 WD after the date sent (today at the earliest) |
| D9 | **Contract comment categories** | Ch 5: A Standard (Legal decides) / B Material (CEO) | A editorial / B legal / C commercial | Two categories as in v2 | **Applied.** A Standard: Legal accepts or rejects (a rejection needs the reason). B Material: the affected area is recorded and the CEO decides. Value, payment terms and deadlines are refused here and go through the commercial terms change, which versions the locked terms |
| D10 | **Invoice as a gate** | Ch 6: not an accounting system; invoice optional, due date from trigger + term | An invoice must be issued before a payment can be recorded | Invoice number/file optional; due date computed | **Applied.** An instalment falls due at trigger + payment term and opens a collection task; an invoice (number, date, file) can be recorded and may set another due date; overdue alerts use the due date. The SWIFT confirmation file is optional |
| D11 | **Instalment triggers per elevator** | Ch 7–9 track delivery, installation and handover per elevator | Triggers are project-level | Instalment becomes due when *all* elevators reach the milestone (or per elevator if the contract says so) | **Applied** as the default: triggers stay project-level, which means all elevators; the schedule form says so. Per-elevator triggers need per-elevator delivery and installation tracking (Stage 3) |

### 1.2 New rules where the specification leaves a gap

| # | Topic | Gap | Proposed default |
|---|---|---|---|
| D12 | **Technology stack** | §18 recommends React + TypeScript + PostgreSQL but requires compatibility with the development platform | Keep ASP.NET Core (.NET 10) server and workflow engine; **move SQLite → PostgreSQL with EF Core migrations at the start of Stage 2**; keep Blazor for the UI (one language, server-side permission checks, no separate API surface to secure). Switching the UI to React later is possible because all rules live in `SafetyElevators.Core` |
| D13 | **Who assigns tasks** | §6 "authorized managers may assign operational tasks within their teams"; Ch 0.6 "the CEO can change the responsible" | Applied: CEO transfers any task and sets project responsibles; managers with *Assign tasks* (Sales Manager, Technical Manager, Maintenance Manager, Service Manager by default) assign only **unassigned** tasks of their own department |
| D14 | **Sales Manager visibility** | Ch 1–3 give the Sales Manager team dashboards and KPIs, but Ch 0 says access is by assignment | Applied: Sales Manager sees all projects by default (revocable per person). One sales team; team hierarchy deferred |
| D15 | **Approval of commercial revisions** | Ch 3: every commercial revision (discount, payment terms, delivery, warranty, free maintenance) needs the CEO | CEO always; Sales cannot communicate a change before approval |
| D16 | **Duplicate customer rule** | Ch 1: exact duplicate = NIPT + Country + Name, blocked with "request access from CEO" | Exact = NIPT + Country; possible = similar name / e-mail / phone / website; "request access" creates a CEO task (transfer or co-access) |
| D17 | **Deadlines** | Several tasks have no deadline in the text | Provide info 2 WD; review survey request 1 WD; site survey 5 WD; report review 2 WD; deviation review 2 WD; customer technical approval 3 WD; CEO approvals 2 WD; send quotation 1 WD; final technical verification 5 WD; contract preparation 5 WD; initial financial review 2 WD; escalation to Sales Manager at 2 WD overdue, CEO at 5 WD |
| D18 | **Currency** | Hyundai quotations may be in another currency | Quotations and contracts in EUR; non-EUR costs stored with a dated, frozen exchange rate |
| D19 | **Hyundai supplier schedule** | "Use the real Hyundai terms, never assume" | Supplier schedule lines entered from the Hyundai proforma (trigger, %, flags *required before production* / *required before release*); 30/70 only as a pre-fill |
| D20 | **Delay attribution** | §8 requires separating delays caused by employee / customer / supplier / subcontractor / external | A *delay cause* is required when an overdue task is completed or its deadline is moved (see §6.4) |
| D21 | **Templates** | §13: official templates uploaded and mapped to fields | v1: built-in field-mapped templates (DOCX merge → PDF); CEO uploads/edits versions; e-signature = generated PDF + signed upload |
| D22 | **Warranty and free maintenance** | Start date basis not defined | Warranty months on the contract, starting at handover per elevator; free maintenance 6 months per elevator from handover |
| D23 | **Service priorities** | No SLA values | Critical 4 h, High 24 h, Medium 72 h, Low 5 WD |
| D24 | **Sign-in method** | Ch 0.4.1 "e-mail and a secure authentication method" | Applied: e-mail + strong password, lockout, server-side session revocation. Proposed for Stage 2: two-factor (authenticator app) for CEO and Finance, password reset by e-mail once an e-mail sender is connected |
| D25 | **Demo sign-in** | §20 "avoid mock features presented as functional" | One-click demo sign-in stays only for demo installations (`Demo:EnableDemoSignIn`); real installations turn it off and bootstrap the CEO from `Admin:*` settings |

Chapter-level open points that do not block Stage 2 are listed in the gap analysis (§7).

---

## 2. System architecture

```
Browser ──HTTPS──► ASP.NET Core 10 (Blazor Web App, interactive server)
                     │  Cookie auth · antiforgery · security-stamp revalidation (1 min)
                     │  Pages / components (role workspaces)  ──calls──►  SafetyElevators.Core
                     │                                                    ├─ AccountService      (registration, approval, roles, permissions, audit)
                     │                                                    ├─ WorkflowService.*   (one partial per process stage)
                     │                                                    ├─ TaskAssignment      (responsible resolution, UNASSIGNED, reassignment)
                     │                                                    ├─ AccessScope         (default-deny project scope)
                     │                                                    ├─ CustomerService, ReportService
                     │                                                    └─ AppDbContext (EF Core) ── SQLite today → PostgreSQL (Stage 2)
                     ├─ AlertBackgroundService (hourly: overdue tasks, payments, escalations, production alerts)
                     └─ /files/{id}  private document store (permission-checked download)
```

Principles applied:

- **Centralized workflow engine.** Every business action is one `WorkflowService` method that checks the actor, the
  project's status and the mandatory data, then changes state, closes and opens tasks, notifies and logs — in one
  database transaction. The UI never changes data directly.
- **Centralized permission management.** `RoleCatalog` (roles → default permissions), per-user grants/revocations,
  `Access.Can(user, permission)` and `AccessScope` (which projects a user may touch). The scope is attached to the
  `DbContext`, and `SaveChanges` refuses any change to project data outside it, so a missing UI check cannot leak
  write access.
- **Server-side confidentiality.** Data the viewer may not see (purchase costs, margins, supplier payments,
  confidential history lines) is removed before the object leaves the service, not hidden in the page.
- **Background jobs.** Hosted service today; for Stage 3 (monthly maintenance visits, forecasts) a persistent job
  table with idempotent keys.
- **Hosting.** Docker image, Render Blueprint (Frankfurt). Production: a paid plan with a persistent disk or managed
  PostgreSQL, daily backups with a documented restore test (spec §17), HTTPS only.

Stack decision: see D12.

---

## 3. Database design

### 3.1 Stage 1 tables (built)

| Table | Key fields | Constraints / notes |
|---|---|---|
| `Users` | Name, Email, NormalizedEmail, Phone, Status (PendingApproval / Active / Rejected / Deactivated), PasswordHash, SecurityStamp, FailedSignInCount, LockoutEnd, RegisteredAt, ApprovedAt, ApprovedById, DeactivatedAt, LastSignInAt | Unique NormalizedEmail. Users are never deleted (history keeps its actor) |
| `UserRoles` | UserId, Role, IsDefaultAssignee, AssignedAt | PK (UserId, Role); a user may hold several roles |
| `UserPermissions` | UserId, Permission, IsGranted | PK (UserId, Permission); grant or revoke against the role defaults. *Administer users* cannot be granted |
| `ProjectMembers` | ProjectId, UserId, Role, AssignedAt, AssignedById, EndedAt | Index (ProjectId, UserId, Role). Ended rows are kept (who was responsible when) |
| `AuditLog` | At, ActorId, Action, Details, SubjectUserId, ProjectId | Append-only: approvals, role and permission changes, deactivations, transfers |
| `Tasks` | + AssignedUserId nullable (= UNASSIGNED) | Assignee resolved automatically, see §4.1 |
| `Events` | + Confidential | Cost / margin history lines visible only with *See purchase costs* |

### 3.2 Existing process tables (spec v1, kept)

`Customers`, `Projects`, `Elevators` (+ owned `PriceSheet`), `SiteMeasurements`, `Documents`, `InfoRequests`,
`Notifications`, `NotificationReads`, `Messages` (outbox), `Approvals`, `Deviations`, `Drawings`, `Quotations`,
`QuotationLines`, `Counteroffers`, `LostRecords`, `WonRecords`, `Contracts`, `CommercialTerms`, `ContractVersions`,
`ContractComments`, `Instalments`, `Invoices`, `ClientPayments`, `SupplierPayments`.

Columns changed for D1–D11: `Projects` + ApprovedCostBasis (replaces ApprovedMinMarginPct), VerificationSnapshot;
`LostRecords` one-to-many per project + ReopenedAt / ReopenedById (archived, never deleted); `Messages` + Method;
`ContractComments` + Area; `Instalments` + DueDate; `SupplierPayments` DocumentId nullable. New enum values: project
status DECISION POSTPONED, technical status SITE SURVEY REQUIRED, approval type *Supplier payment*, task *Site survey*.

### 3.3 Planned tables (designed now, built in the stage shown)

| Stage | Table | Purpose / main fields | Relationships & constraints |
|---|---|---|---|
| 2 | `CustomerContacts` | name, function, phone, e-mail, IsPrimary | N:1 Customer; exactly one primary |
| 2 | `SiteSurveys` | request reason, preferred date, assigned engineer, result (Suitable / With conditions / Additional info / Not feasible), TM decision, status (8) | N:1 Project; report as Document |
| 2 | `ElevatorValueSources` | field, customer value, site-verified value, chosen source, chosen by | N:1 Elevator |
| 2 | `HyundaiQuotations` | reference, date, validity, currency, prices, terms, lead time, revision, file | N:1 Project; one *current* per revision chain |
| 2 | `CostCalculations` | version, status (Draft / Submitted / Approved / Returned), exchange rates frozen, submitted/approved by/at | N:1 Project; price locked once approved; any cost change creates a new version |
| 2 | `QuotationTemplates` | version, file, field map, active flag | CEO-only edit |
| 2 | `FollowUps` | date, method, contact person, result (8), notes, next date | N:1 Project / Quotation |
| 2 | `CommercialRevisions` | type (discount / payment terms / delivery / warranty / free maintenance / other), proposed values, CEO decision | N:1 Quotation |
| 2 | `PaymentScheduleLines` (customer + supplier) | party, trigger, %, amount, due rule, *required before production / release* flags, state | N:1 Contract; copied read-only at signing; changes only through a CEO-approved terms version |
| 2 | `CashSnapshots` | date, opening balance, entered by | Basis of the cash-flow forecast |
| 2 | `ApprovalRules` | approval type, condition (threshold), approver role | Configurable routing (D1, D3) |
| 2 | `TaskDelays` | task, cause (Employee / Customer / Supplier / Subcontractor / External), note | N:1 Task — feeds fair performance analytics |
| 3 | `ProductionOrders` (+ date history) | Hyundai order no., confirmation, start, estimated completion, EXW date, status | N:1 Project, N:N Elevators |
| 3 | `TransportQuotes`, `Shipments`, `ShipmentDocuments` | mode (sea / road / air), booking, tracking, ETA, partial shipments, checklist | Shipment N:N Elevators; also used for warranty parts |
| 3 | `CustomsClearances` | agency, transit document, status | 1:1 Shipment |
| 3 | `SiteReadinessChecks`, `SiteRequirements` | delivery / installation readiness, pending customer works, responsible party | N:1 Project |
| 3 | `MaterialHandovers`, `Issues` | damage/shortage, category, critical flag | Elevator-level |
| 3 | `Installations`, `InstallationReports`, `InternalInspections` | per elevator status (Not started → Authorized → In progress → Completed → Ready for inspection), checklist | 1:1 Elevator |
| 3 | `ExternalInspections`, `Certificates`, `Handovers` | attempt, body, result (immutable), report; certificate number; handover report | N:1 Elevator |
| 3 | `Contracts.Type` | Customer / Subcontractor / Maintenance | Contract becomes 1:N per project |
| 3 | `MaintenanceContracts`, `MaintenanceVisits`, `MaintenanceReports` | free period, fee, visits unique per (elevator, month), QC review | N:1 Elevator |
| 3 | `ServiceRequests`, `Interventions`, `JqprCases`, `StockMovements` | priority, SLA, warranty status, JQPR reference and status | Project → Elevator → ServiceRequest → JqprCase → Shipment |
| 4 | `KpiSnapshots` (materialized views in PostgreSQL) | daily task, sales, cash and installation aggregates | Read-only, rebuilt nightly |

All rows keep `CreatedAt/By`; records that the specification says are "never deleted" (documents, versions,
contracts, inspections) get a `SupersededAt` instead of a delete.

---

## 4. Workflow and authorization mapping

### 4.1 Engine rules (chapter 0.6–0.7) — built in Stage 1

| Rule | Implementation |
|---|---|
| Every task has a responsible user | Responsible resolved when the task is created: (1) the project's responsible for the role (`ProjectMembers`); (2) the CEO-designated *default responsible* of the role; (3) the only active holder of the role; otherwise **UNASSIGNED** + "UNASSIGNED TASK" alert to the CEO |
| Responsible gets project access | Assigning a task makes the person a project member for that role |
| Transfers need authorization | CEO: any task, any project role (Team tab, Administration). Managers with *Assign tasks*: only unassigned tasks of their department (Tasks → Unassigned). Everyone else: refused. Every transfer is logged on the project and in the audit log, and both people are notified |
| Process continuity (Rule 12) | Deactivating a user or removing a role ends their project memberships and re-resolves their open tasks; history is kept |
| Default access denied | Read: projects, customers, documents, notifications and tasks are filtered by `AccessScope`. Write: `SaveChanges` rejects changes to other projects |
| Confidentiality (Rule 11) | Costs/margins removed without *See purchase costs*; supplier payments and cash position removed without *See financials*; Finance tab and cash exposure report hidden |
| Audit trail (Rule 9) | `Events` per project; `AuditLog` for administrative actions |

### 4.2 Default permissions per role

| Permission | Roles by default |
|---|---|
| View all projects | CEO, Sales Manager |
| Register customers and projects | CEO, Sales Manager, Sales Agent (own customers only) |
| See purchase costs and margins | CEO, Quotation Specialist |
| Edit the Price Builder | Quotation Specialist |
| Approve prices / contract changes | CEO |
| Approve supplier payments | CEO |
| See financials | CEO, Finance Specialist |
| Assign unassigned tasks in own department | CEO, Sales Manager, Technical Manager, Maintenance Manager, Service Manager |
| Management reports | CEO, Sales Manager, Maintenance Coordinator, Finance Specialist |
| Administer users (not grantable) | CEO |

The data-export permission is added together with its feature (Stage 4), so that no permission exists that nothing
checks.

### 4.3 Process map (event → validation → task → role → deadline)

| Ch | Event | Validation | Next task → role | Deadline | Approval | Built? |
|---|---|---|---|---|---|---|
| 0 | User registers | e-mail unique, strong password | CEO alert *New registration* | — | CEO approve + roles | ✅ |
| 1 | Project registered | mandatory fields | Complete registration → Sales Agent | 10 WD | — | ✅ |
| 1 | Site survey requested | reason, preferred date | Review request → Technical Manager → Perform survey → Site Engineer → Review report → TM | 1 / 5 / 2 WD | TM | Stage 2 |
| 1 | Submit for quotation | validation list, confirmation | Prepare quotation → Quotation Specialist | requested date | — | ✅ (v1 rules) |
| 2 | Deviation found | technical parameter, reason | Review deviation → TM → Customer approval → Sales | 2 / 3 WD | TM, customer | Partly (no TM review) |
| 2 | Cost calculation submitted | costs complete | CEO price approval → CEO | 2 WD | CEO always (D1) | ✅ (no cost-calculation versions yet) |
| 2 | Price approved | — | Generate quotation (template) → QS → Send quotation → Sales | 1 WD | — | Partly (print page, no template) |
| 3 | Quotation sent | marked sent: recipient, date, method | Follow-up → Sales Agent | 3 WD from the date sent | — | ✅ (D8) |
| 3 | Commercial revision | type, values | Commercial revision approval → CEO | 2 WD | CEO always (D15) | Partly (counteroffer) |
| 3 | Won | proof, approved price | Final technical verification → TM; Prepare customer contract → Legal (parallel) | 5 WD | — | ✅ (D7) |
| 3 | Lost | reason, competitor + brand, reliability | Notify Sales Manager | — | — | Partly (2 reliability levels) |
| 4 | Final technical verification | decision A / B / C | Verified → notify Legal; B → site survey → Site Engineer → back to TM; C → revision | 5 WD | CEO if price impact | ✅ (D4) |
| 5 | Contract draft / comments | standard vs material | Material → CEO | 2 WD | CEO | ✅ (D9) |
| 5 | Pre-signing validation (8 checks) | technical verified, terms match | Upload signed → Confirm signed → Initial financial review → Finance | 2 WD | — | Partly (technical gate D5 ✅) |
| 6 | Supplier payment due | schedule line, funds | Review (Finance) → Approve (CEO) → Record payment | 7 days before due | CEO (D3) | ✅ for Hyundai (task opens at the event, not 7 days before a schedule date) |
| 6 | Production activation | signed + verified + order conditions + required payment | Confirm production order → Supply Chain Specialist | — | — | Partly (signed + verified ✅; order-conditions checklist missing) |
| 7 | EXW confirmed | — | Transport planning → SCS; customs; *check site readiness* → Installation Engineer | −10 days | CEO if over budget | Stage 3 |
| 8 | Delivered | handover report | Installation authorization (per elevator) → IE | — | — | Stage 3 |
| 9 | Installation completed | internal inspection passed | Arrange final inspection → Certification Coordinator → Handover | — | CEO for handover exception | Stage 3 |
| 10 | Handover | maintenance contract | Monthly visit per elevator → Maintenance Technician → QC review → Maintenance Coordinator | monthly | — | Stage 3 |
| 11 | Service request | priority, warranty status | Intervention → Technician; defect → JQPR → SCS | SLA (D23) | — | Stage 3 |

---

## 5. User interface structure

**Navigation (built):** Dashboard · My tasks (+ *Unassigned* for managers who assign tasks) · Approvals (approvers
only) · Projects · Customers (customer managers and all-project viewers) · Reports (*Management reports*) ·
Administration (CEO) · My account (name in the sidebar) · Sign out.

**Role workspaces.** Home shows the user's own tasks, overdue items, approvals they can decide and the pipeline of the
projects they can access. Each project page has one tab per process stage; the Finance tab appears only with
*See financials*; the **Team** tab lists the responsible people and lets the CEO set or end responsibilities and move tasks.

**CEO Administration panel (built, ch 0.8):**

| Tab | Content |
|---|---|
| New registrations | Pending users; approve with roles (default-responsible flag per role) and permission overrides, or reject with a reason |
| Users | Active / deactivated / rejected; roles, permissions with the effective result, project responsibilities, set password, deactivate / reactivate, personal history |
| Roles & responsibles | The 17 roles, who holds them, who receives new tasks, default permissions; warnings where new tasks would be UNASSIGNED |
| Task monitoring | Unassigned tasks with an *Assign to* control; overdue tasks |
| Audit log | Every administrative action |

**Planned dashboards** (spec §7 and chapter dashboards):

| Stage | Dashboard | Sections |
|---|---|---|
| 2 | Sales Agent / Sales Manager | Quick actions; my tasks by deadline and priority; my projects; survey status; follow-ups due; team KPIs (manager) |
| 2 | Quotation Specialist | Requests by deadline; Hyundai responses due; deviations awaiting decision; approvals returned |
| 2 | Technical Manager / Site Engineer | Survey requests; surveys assigned; reports to review; final verifications |
| 2 | Legal | Contracts by status; material changes waiting for the CEO; ready for signature |
| 2 | Finance | Upcoming receivables; payments needing approval; cash-flow forecast 7/30/60/90/custom; overdue |
| 2 | CEO approvals | Pending price, contract and payment approvals in one list with live recalculation |
| 3 | Supply chain, installation, certification, maintenance, service | Per chapter 7–11 (sections A–F) |
| 4 | CEO executive dashboard | A Business · B Operations · C Financial · D Maintenance & service · E Employee performance · F Approvals; every figure drills down |

Responsive layout (desktop / tablet / phone) is required (§3); the technician and site forms in Stage 3 are designed
phone-first.

---

## 6. Analytics and KPI framework

### 6.1 Data captured from Stage 1 onwards

Every task stores role, responsible, created, due, completed, completed-by and outcome; every transfer, approval and
status change is an event with actor and time. These are the raw facts for all performance indicators, so no
employee has to report anything separately (§8).

### 6.2 Core formulas

| KPI | Formula | Source |
|---|---|---|
| On-time completion % | tasks completed with `CompletedAt ≤ DueDate` ÷ completed tasks with a due date, per user / role / department / period | Tasks |
| Average completion time | mean(`CompletedAt − CreatedAt`) in working days, per task type | Tasks |
| Active workload | open tasks per user, weighted by task type complexity (weights set by the CEO) | Tasks |
| Returned for correction % | tasks closed with outcome *Returned / Modify / Return for correction* ÷ tasks of that type | Approvals, Tasks |
| Conversion rate | Won ÷ (Won + Lost) by count and by value, per agent / period | WonRecords, LostRecords |
| Time to decision | Won/Lost date − first quotation sent date | Events |
| Follow-up compliance | follow-up tasks closed on time ÷ follow-up tasks | Tasks |
| Quotation preparation time | first quotation released − quotation requested | Events |
| Losses by brand / reason (confirmed vs reported vs unverified) | count, value | LostRecords |
| Expected profit | approved selling price − estimated cost (approved cost calculation) | CostCalculations |
| Latest forecast profit | approved price − (actual recorded costs + remaining estimated costs) | Supplier payments, cost lines |
| Cost variance | latest forecast cost − original estimated cost; alert when > configurable % | as above |
| Net cash position (project) | collected from client − paid to suppliers | Instalments, payments (built) |
| Projected balance (company) | opening snapshot + expected incoming − expected outgoing, by day | Payment schedules, snapshots |
| Liquidity alert | projected balance < minimum cash buffer on any day in the window | as above |
| Supplier delivery performance | actual EXW − confirmed EXW | Production orders (Stage 3) |
| Installation duration / delay | completed − authorized, vs planned | Installations (Stage 3) |
| Maintenance compliance | visits completed in month ÷ visits due | Maintenance visits (Stage 3) |
| Service response / resolution time | first intervention − request; resolved − request, vs SLA | Service requests (Stage 3) |
| JQPR processing time | Hyundai decision − submission | JQPR cases (Stage 3) |

### 6.3 Forecasts (rule-based first, §10)

Sales forecast = Σ (open quotation value × stage probability), probabilities from historical conversion per stage once
there are at least 20 closed projects, configurable before that. Installation forecast = EXW + transit + customs +
historical installation duration. Maintenance revenue = active contracts × fee from the end of the free period, with
expiry and renewal assumptions shown separately. Every forecast marks confirmed values vs estimates.

### 6.4 Fair evaluation

When a task is completed late or its deadline is moved, the responsible picks the delay cause (D20). Performance
views show delays by cause and never rank people by task count alone (§8). The data structure (`TaskDelays`) is part
of the Stage 2 schema.

---

## 7. Requirements gap analysis

Status: ✅ built · ◐ partly built / differs · ✗ not built.

### Chapter 0 — Organization, roles, user management

| Requirement | Status | Note |
|---|---|---|
| Personal registration with e-mail and secure sign-in | ✅ | Password ≥ 10 characters with letters and a digit/symbol; lockout after 5 failures for 15 min. Two-factor and e-mail password reset: D24 |
| Pending CEO approval, no access before roles | ✅ | |
| 17 roles, several roles per user | ✅ | |
| Permissions by role, project, information type and action | ✅ | Role defaults + per-user grant/revoke; project scope by responsibility |
| CEO panel (users, responsibilities, access, monitoring) | ✅ | "Processes awaiting approval" is the Approvals page |
| Automatic assignment, UNASSIGNED + CEO alert | ✅ | |
| Transfers authorized and logged | ✅ | |
| Departure does not stop processes | ✅ | |
| Data export (§17) | ✗ | Stage 4 (Excel/PDF per report; full JSON/CSV export for the CEO) |
| Backups and restore procedure (§17) | ✗ | Operational: needs the production database choice (D12) |

### Chapter 1 — Customer & project registration

◐ Customer and project registration, duplicate checks, elevator data and documents exist. Missing: country field and
country-scoped duplicate rule (D16), multiple contacts with a primary, 9-value lead source, project ID format
`AL-2027-0047`, duplicate *project* check, 23 elevator fields with 10 mandatory, duplicate-elevator action, the whole
site survey process (request → TM review → survey → report → TM decision) with customer vs site-verified values,
document versions with a *verified* flag, explicit *Validate project* with a clickable issue list, change management
after submission (reason, previous value, notify QS) instead of a hard lock.

### Chapter 2 — Quotation

◐ Hyundai registration, deviations, drawings, Price Builder, revisions, and CEO approval of every price with RETURN FOR
COST REVISION (D1) exist. Missing: information review step, Hyundai quotation entity (validity, currency, terms, lead
time, revisions) and expected-response monitoring, TM review of deviations, a screen for the CEO to change the default
margin (it is a setting today), frozen exchange rates (D18), cost calculation versions, template-generated quotation
(PDF + editable copy) with number `SE-AL-2027-0047-R00`, 13 quotation statuses. Fixed in Stage 1: cost and margin leaks to Sales through the
history, follow-up outcomes, revise-task descriptions, Finance tab and reports.

### Chapter 3 — Follow-up & client decision

◐ MARK AS SENT (D8), follow-up tasks, counteroffers to the CEO, *Decision postponed* as an active status (D6), Won with
proof and the approved price (D7), Lost form, loss reports and reopening that keeps the lost record exist. Missing:
follow-up form with 8 results and next date, Sales Manager notification on overdue follow-ups, technical + commercial
revision in one negotiation, commercial revision types with CEO decision (D15), loss reliability with three levels and
competitor brand, Sales Manager KPIs.

### Chapter 4 — Final technical verification

✅ Decision A/B/C by the Technical Manager, site survey on request (Site Engineer → back to the TM), technical
revision through the deviation process, confirmation snapshot (quotation version, configuration, drawing revisions),
Legal notification, optional site measurements (D4). Shares the site survey with Ch 1 once M2 builds the survey
request before quotation.

### Chapter 5 — Legal

◐ Versioned drafts and finals, client comments in two categories (D9), CEO approval of material changes, technical gate
before finalization and signing (D5), signing. Missing: Legal dashboard, contract template auto-fill, the seven v2
contract statuses, CEO verbs per approval type (REQUEST REVISION), pre-signing validation with 8 checks,
upload-then-confirm signing, Sales Agent may no longer request term changes directly.

### Chapter 6 — Finance

◐ Instalments due from trigger + term with optional invoices (D10), collections, CEO-approved Hyundai payments (D3)
with the client advance shown instead of Gate #1 (D2), optional SWIFT file, ledger and escalation exist. Missing:
initial financial review task, supplier schedule from real Hyundai terms (D19), payment-terms modification via CEO,
cash-flow forecast with opening balance and liquidity alert, production activation checklist.

### Chapters 7–11 — Supply chain, installation, certification, maintenance, service

✗ Not built beyond the v1 production status track (production started → … → installed). Entire chapters are Stage 3
and need the per-elevator data model in §3.3. Open points with proposed defaults:

| # | Point | Proposed default |
|---|---|---|
| 7.1 | Production follow-up task naming | One task: CONFIRM PRODUCTION ORDER |
| 7.2 | Several production orders per project | Data model 1..N; v1 UI one per project |
| 7.3 | Transport cost approval | Budget = freight + local transport in the accepted quotation; CEO approves above budget or above a CEO-set limit; reason required when not the cheapest quote |
| 7.4 | EXW vs payment | EXW never blocked; pickup blocked if the supplier terms require payment before release |
| 8.1 | Delivery conditions not ready | Alert SCS / IE / Sales; does not block transport |
| 8.2 | Installation authorization | Per elevator: 4 automatic checks (materials, readiness, signed subcontract, technical documents) + 2 attestations (no critical blockers, safety) |
| 8.3 | Internal inspection checklist | Editable by the CEO; placeholder list until supplied |
| 9.1 | FAILED vs CORRECTIVE result | Both create correction tasks; FAILED needs a new inspection attempt |
| 9.2 | Partial handover | Per elevator; project complete when all are handed over or the CEO approves an exception |
| 10.1 | No maintenance contract at handover | "Verify maintenance contract" task for the Maintenance Manager |
| 10.2 | When a visit counts as completed | After QC approval (10.8 and the final flow disagree) |
| 10.3 | Paid maintenance billing | Finance task per period in v1 |
| 10.4 | Alert lead times | Contract expiry 60 days; free period end 30 days |
| 11.1 | Who opens service requests | Service Manager, Maintenance Technician, Installation Engineer, Technical Manager |
| 11.2 | Manufacturing defect | Technician flags, Service Manager confirms, TM verifies; JQPR coordinated by SCS |
| 11.3 | JQPR rejected | Service Manager's final decision (repair at company cost / charge customer) |

### Master instructions

| § | Requirement | Status |
|---|---|---|
| 3 | Simplicity, responsive UI | ◐ responsive layout exists; role dashboards Stage 2 |
| 5–6 | Security, default deny, server-side enforcement | ✅ Stage 1 |
| 7 | CEO executive dashboard | ✗ Stage 4 (data captured now) |
| 8 | Employee performance analytics | ✗ Stage 4 (task data captured; delay cause Stage 2) |
| 9 | Reports with filters, Excel/PDF export | ◐ loss, pipeline, agents, cash exposure; export ✗ |
| 10–11 | Forecasting, profitability | ✗ Stage 2 (cash) / 4 (others) |
| 12 | Smart alerts with priority and escalation, no excessive notifications | ◐ overdue, escalation, production alerts; priorities ✗ |
| 13 | Document templates | ✗ Stage 2 (quotation, contract), 3 (others) |
| 15 | Elevator lifecycle record | ◐ elevator exists; per-elevator tracks Stage 3 |
| 16 | Warranty / JQPR | ✗ Stage 3 |
| 17 | Encrypted communication, protected storage, audit, deactivation | ✅ HTTPS, private files behind permission checks, audit log, deactivation keeps history |
| 18 | PostgreSQL, migrations, job processing | ✗ Stage 2 (D12) |
| 20 | Testing of every major function | ✅ for built functions (49 tests) |

### Missing information to request from Safety Elevators

1. Official templates: quotation, customer contract, subcontractor contract, site readiness, material delivery,
   installation inspection, final handover, maintenance report, service report.
2. Standard Hyundai payment terms (advance %, balance trigger, LC / usance) and typical lead times.
3. Internal inspection checklist and the external inspection bodies used.
4. Maintenance contract standard (fee basis, free period, visit frequency) and SLA expectations for service.
5. Opening cash balance and minimum cash buffer for the forecast.
6. The list of employees with their roles, and who is the default responsible per role.

---

## 8. Development roadmap

| Stage | Scope | Depends on | Exit criteria |
|---|---|---|---|
| **1 Foundation** (done) | Accounts, CEO approval, roles, permissions, project scope, task assignment / transfer, audit, confidentiality fixes, Administration panel, Team tab | — | §9.2 Stage 1 tests green; CEO can run the company's user lifecycle without a developer |
| **1b Platform hardening** | PostgreSQL + EF migrations; backups and restore drill; e-mail sender (SMTP / Microsoft Graph) for notifications, password reset and two-factor; delay-cause field | D12, D24 | Restore tested; migrations in CI |
| **2 Commercial & financial** (business rules D1–D11 done) | Ch 1 site survey and data changes; Ch 2 Hyundai quotations, cost calculation versions, template quotation; Ch 3 follow-up form, revisions; Ch 5 contract v2 statuses, template and pre-signing checks; Ch 6 supplier schedules, cash-flow forecast; role dashboards | Stage 1b; decisions D15–D19, D21 | Acceptance per §9.1 for each process; end-to-end test from registration to production activation |
| **3 Operations** | Ch 7 production / transport / customs; Ch 8 site readiness and installation; Ch 9 inspection, certification, handover; Ch 10 maintenance; Ch 11 service, warranty, JQPR; per-elevator tracks; phone-first field forms | Stage 2 contracts and schedules; open points 7.x–11.x | End-to-end test from production order to first maintenance visit and a JQPR case |
| **4 Business intelligence** | CEO executive dashboard, employee performance, profitability, forecasts, risk alerts, Excel/PDF export, KPI snapshots | Data from stages 1–3 | Every indicator reconciles with the underlying records and drills down |

---

## 9. Implementation and test plan

### 9.1 Acceptance criteria (spec §20, applied to every feature)

A feature is complete only when: the interface works; data is stored correctly; permissions are enforced **on the
server**; mandatory validations run; the next task is created for the right person with a deadline; notifications are
generated for the relevant users only; the information appears in reports; and an automated test drives the process
with realistic data.

### 9.2 Stage 1 verification

| Area | Automated test(s) |
|---|---|
| Registration → pending → CEO approval → sign-in | `Registration_waits_for_ceo_approval_and_roles_before_any_access` |
| Duplicate e-mail, weak password, lockout | `Registration_rejects_duplicates_and_weak_passwords_and_wrong_passwords_lock_the_account` |
| Only the CEO administers; one CEO always remains; *Administer users* not grantable | `Only_the_ceo_manages_access_and_the_company_keeps_one_ceo` |
| Default deny (projects, customers, writes) | `Sales_agents_see_and_change_only_their_own_projects_and_customers` |
| Same role ≠ same projects; UNASSIGNED + CEO alert; CEO assignment grants access | `Same_role_does_not_mean_same_projects_unassigned_tasks_go_to_the_ceo` |
| Managers assign only within their department | `Managers_assign_unassigned_tasks_only_inside_their_department` |
| Default responsible | `The_ceo_designated_default_receives_new_tasks_of_the_role` |
| Deactivation: access cut, sessions revoked, tasks moved, history kept | `Deactivation_cuts_access_keeps_history_and_moves_open_tasks` |
| Role removal hands tasks over | `Removing_a_role_hands_its_open_tasks_to_the_next_responsible` |
| Project transfer between agents | `Ceo_transfers_a_project_to_another_sales_agent` |
| Cost, margin and supplier-payment confidentiality; revocation | `Costs_margins_and_supplier_payments_are_removed_for_users_without_the_permission` |
| Notifications only to people on the project | `Role_broadcast_notifications_reach_only_people_on_the_project` |
| Documents only for assigned users | `Inactive_or_unassigned_users_cannot_open_documents` |
| Whole v1 workflow still works under the new access model | 30 existing workflow tests |

Manual checks done in the browser on a fresh demo database: registration → sign-in refused while pending → CEO
approval with a role → sign-in; role coverage showing UNASSIGNED warnings; a newly approved user sees no projects and is
refused on a project URL, the Administration panel, Reports and document downloads; a Sales Agent sees only their own
projects, no purchase costs or margins on the Quotation and History tabs, no Finance tab (also refused by URL) and a
read-only Team tab; a failed sign-in no longer puts the e-mail address in the URL. The CEO's Team-tab actions (set
responsible, move task) are covered by automated tests, not clicked through.

### 9.3 Stage 2 business rules (D1–D11) verification

| Decision | Automated test(s) |
|---|---|
| D1 CEO approves every price; QS cannot set the margin | `The_ceo_approves_every_price_whatever_the_margin`, `Every_quotation_waits_for_ceo_price_approval_and_the_qs_cannot_set_the_margin` |
| D1 Return for cost revision; no second approval on an approved price | `Ceo_can_return_a_price_for_cost_revision_and_the_next_submission_needs_a_new_approval`, `A_price_the_ceo_already_approved_needs_no_second_approval_on_unchanged_costs`, `Every_counteroffer_goes_to_the_CEO_then_R01_is_generated_at_that_price_without_second_approval` |
| D2, D3, D10 Production activation without the client advance; CEO-approved supplier payments; instalments due without invoice | `Hyundai_advance_needs_ceo_approval_but_not_the_client_advance`, `Full_flow_from_registration_to_installation_respects_every_gate`, `Overdue_payment_alerts_finance_then_escalates_to_the_ceo` |
| D4 Decision A/B/C, site survey returns to the TM, snapshot, Legal notified | `Technical_manager_can_require_a_site_survey_which_returns_the_task_before_confirmation`, `Technical_deviation_with_price_impact_blocks_verification_until_approved` |
| D5 Contract finalized only after Technically Verified | `Contract_cannot_be_finalized_before_the_technical_manager_confirms` |
| D6 Decision postponed stays active; reopening keeps the loss record | `Decision_postponed_keeps_the_project_active_and_resumes_follow_up`, `Reopening_a_lost_project_keeps_the_lost_record_out_of_the_reports` |
| D7 Won needs proof and the approved price | `Won_requires_proof_and_the_approved_price_and_opens_legal_and_technical_verification` |
| D8 MARK AS SENT | `Mark_as_sent_records_recipient_date_and_method_and_follow_up_runs_from_the_date_sent` |
| D9 Standard vs material contract changes | `Contract_changes_are_standard_for_legal_or_material_for_the_ceo` |
| D11 Project-level triggers (all elevators) | covered by the full-flow test; per-elevator triggers are Stage 3 |

### 9.4 Milestones for the next stages

| Milestone | Content | Tests to add |
|---|---|---|
| M1 (1b) | PostgreSQL, migrations, backup/restore, e-mail sender, two-factor for CEO/Finance | migration up/down on a copy of production data; restore drill; sign-in with 2FA |
| M2 | Ch 1 v2 + site survey | survey routing and deadlines; customer vs verified values; change after submission notifies QS |
| M3 | Ch 2 v2 (cost versions, templates, Hyundai quotation entity) | cost versions kept; generated quotation contains no cost |
| M4 | Ch 3 v2 follow-up form and commercial revisions (D15) | 8 follow-up results with next date; revision types routed to the CEO |
| M5 | Ch 5–6 v2 + cash forecast | contract statuses and pre-signing checks; supplier schedules; forecast numbers for 7/30/60/90 days; liquidity alert |
| M6–M8 | Ch 7–11 | per chapter, end-to-end with several elevators per project |
| M9 | Stage 4 dashboards and exports | indicators reconcile with source records |
