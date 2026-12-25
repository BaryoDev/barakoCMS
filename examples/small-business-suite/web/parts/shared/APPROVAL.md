# Approvals

A staff id in `ApprovedBy` proves nothing: anyone can type it. What the owner or a supervisor agreed to is an entry of the type `approval`, which only
they may create, with their own sign-in. It is never edited or deleted. The entry that needed it names it in a field called `Approval`.

## The entry

| Field | Holds |
| --- | --- |
| `Action` | What is approved. The names in use are below. |
| `Subject` | The id of what it is for: the sale, booking or bill. Not the id of the line or payment. |
| `Amount` | The most it allows. |
| `RequestedBy` | The staff entry of who asked. |
| `ApprovedBy` | The staff entry whose `UserId` is the caller, with the position Owner or Supervisor. The server checks both. |
| `Reason`, `BusinessDate` | Why, and the day it is good for. |

Actions in use: `Refund`, `DepositReturn` (payment, subject: the sale or booking), `Return` (sale, subject: the sale that is returned from),
`Discount` (sale line: any reduction the law does not set, subject: the sale), `Credit` (sale over the credit limit, or any sale on account to a customer without one, subject: the sale),
`Cancel` (a sale or line cancelled at the till, for the note in the log),
`Voucher` (cash voucher by a clerk above the limit, subject: the name of who is paid),
`ProjectCost` (costs of a project paid at once above the same limit, subject: the project; one approval covers all costs that name it, up to the amount together),
`Bill` (hotel: everything one save takes off a bill below the list or the law, or takes back; one approval covers all its lines, up to the amount
together; subject: the booking), `CheckOut` (leaving with an amount open, subject: the booking), `CreditLimit` (a stay on account over the limit, or to a customer without
one, subject: the booking), `LateShift` (a shift of an earlier day, subject: the id the new shift will have, `BusinessDate`: its real day), `StockValue` (goods found or opened in the stock at more than twice their usual cost, subject: the item). Add yours to this list.

## On your content type

1. A field, and a place for it in `optionalFields` when a transition needs the approval:

   ```json
   {"name":"Approval","displayName":"Approval","type":"reference","referenceType":"approval"}
   ```

2. Used once:

   ```json
   {"name":"OneUsePerApproval","fields":["Approval"]}
   ```

   Entries without an approval do not count. Do not add `whenState`: a voided entry has still used its approval.

3. The rule. Change the `if` that says when an approval is needed, the action, the subject and the amount:

   ```json
   {
    "name": "approved",
    "when": "Save",
    "if": [ {"kind":"field","field":"Kind","op":"eq","value":"Deduction"} ],
    "let": [
     {"kind":"field","ref":"{{Approval}}","contentType":"approval","field":"Action","as":"action"},
     {"kind":"field","ref":"{{Approval}}","contentType":"approval","field":"Subject","as":"subject"},
     {"kind":"field","ref":"{{Approval}}","contentType":"approval","field":"Amount","as":"most"},
     {"kind":"field","ref":"{{Approval}}","contentType":"approval","field":"BusinessDate","as":"day"},
     {"kind":"field","ref":"{{Approval}}","contentType":"approval","field":"ApprovedBy","as":"by"}
    ],
    "all": [
     {"kind":"field","field":"Approval","op":"notEmpty","value":""},
     {"kind":"field","field":"let.action","op":"eq","value":"Deduction"},
     {"kind":"field","field":"let.subject","op":"eq","value":"{{Booking}}"},
     {"kind":"field","field":"let.most","op":"gte","value":"{{Amount}}"},
     {"kind":"field","field":"let.day","op":"eq","value":"{{BusinessDate}}"}
    ],
    "set": {"ApprovedBy": "{{let.by}}"},
    "message": "This needs an approval from the owner or a supervisor, for this bill, this day and at least this amount."
   }
   ```

   `set` writes the approver's name from the approval, whatever the caller sent. Refuse `ApprovedBy` where there is no `Approval`.

4. Everybody who writes such entries needs `read` for `approval`. The roles in shared.json have it.

## What shared.json already asks

- `payment`: a `Refund` or `DepositReturn` needs an `Approval` with the same action, whose subject is the `Booking`, or the `Sale` when there is no booking.
  One approval for each payment. `ApprovedBy` is written from it, and refused without it. A deposit is given back only by a `DepositReturn`.
  `BusinessDate` is that of the shift, and `MethodKind` that of the pay method.
- `auditNote`: `Staff` is the caller. `ApprovedBy` is the caller too, or the note names the approval in `Approval`.
- `shift`: opened by its own cashier for today, a day more or less. An earlier day, such as a day without internet that is sent later, needs a
  `LateShift` approval in `Approval`, given for this shift and this day. The day stays the real one. `Close` sends `Key`, the shift's own id, and the server adds up the cash itself.
- `payment`, `sale`, `supplierPayment`, `cashVoucher`, `bankDeposit`, `projectCost`, `projectEntry`: the shift they name is the caller's own. Only an owner or supervisor may name the shift
  of somebody else. The server writes who it was in `EnteredBy`, and who closed a shift in `ClosedBy`, as the sign-in's id. It asks whose shift it is and not
  which one is the latest, so a payment that was made without internet still reaches the shift it was taken in while that is open.
- `customer`: a change of `CreditLimit` is refused for anyone but the owner or a supervisor, also on a new customer.
- `payment` on an account: the server adds up what the customer owes (`Settles` marks what was collected) and asks for a `Credit` approval above the limit.
- `taxSetting`: `ReplacedOn` is the day newer rates start. From that day the older setting is refused on charges and sales, and no newer one can start while
  another is open. `saveTaxRates` in `tax-rates.mjs` ends the old one and starts the new one in a single step, so a Setup screen only calls that.
- `VatBack` and `ExemptBack` on a price line are what a returned line takes back, and count only on a line with a quantity below zero.
- All of these know a person by `staff.UserId`, so sample data and tests must link the staff entries to the users.

## In a command

```js
import { approvalFor } from '../../shared/approval.mjs';

const { approver, approve } = await approvalFor(store, input, ctx, 'A deduction');   // input.approvedBy, or who is signed in
const approval = approve({ action: 'Deduction', subject: booking.id, amount, reason: input.reason });
const line = create('folioLine', ctx.id(), { ...data, Approval: approval.id, ApprovedBy: approver.id });
return command(ctx, [approval, line], { id: line.id });
```

The approval is a step like any other and comes before the entry that names it. Two entries need two approvals; one dialog gives them all.
Where one approval covers several lines of one bill, leave out the uniqueness and compare the sum of the lines that name it, as `taken-off-within-the-approval` in pos.json does.

## On a screen

```js
import { ApprovalFields, approve, noApproval, withApproval } from '../../shared/approval-dialog.mjs';

const form = useForm({ initial: { reason: '', ...noApproval }, submit: async (v) => {
  const who = await approve(v, { store, ctx, staff });                  // checks the name and password with the server
  await run(withApproval(deduct, who.as), { ..., approvedBy: who.approvedBy, reason: v.reason });
} });
html`<${ApprovalFields} ...${{ store, ctx, staff, form }} />`
```

`ApproveDialog` and `useAsking` there are ready dialogs with a reason.

- An owner or supervisor who is signed in is asked for nothing: `who.as` is null and the approval goes in the same batch as the entry.
- For anyone else the approver types a name and password. `who.as` is a store with the approver's own sign-in. `withApproval` sends the approvals with it,
  then the rest goes out as the clerk. The password is not kept, and the sign-in lives only as long as the dialog.
- If the second part is refused, the approval stays, unused. It is good only for that subject, that amount and that day.
- Without internet a clerk cannot get an approval, and the dialog says so. Nothing is queued in its place. An owner or supervisor who is signed in can still
  approve, and the approval waits with the entry.

In tests on LocalStore: give the staff entry the `UserId` of the user who approves, and pass `withApproval(command, { give: async (steps) => ... })`
that sends the steps with `store.user` set to the approver. `approve` in the dialog does this in the practice copy.
