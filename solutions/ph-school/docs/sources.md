# Where each rule comes from

One table per instrument. "Read" says what was actually opened. A rule read in anything but the order
or the law itself is `SecondarySource` in code.

## Republic Act No. 12327, Basic Education Voucher Assistance Act

Read: full text at https://lawphil.net/statutes/repacts/ra2026/ra_12327_2026.html on 24 December 2026.
Approved 12 November 2026. It takes effect 15 days after publication (s.22). The publication date was not
checked. DepEd's implementing rules are due within 60 days of effectivity (s.19) and were not found yet.

| Rule | Section | What the system does |
| --- | --- | --- |
| Kindergarten and elementary vouchers start in SY 2027-2028, if there are funds | 18 | The programme for those grades exists as data from SY 2027, marked "subject to funds". |
| Current ESC and senior high voucher holders continue until they finish basic education | 18 | A continuing grant is not flagged only because the new programme began. |
| Assistance goes only to Filipino citizens in middle-middle-income households and below | 3 | The check asks for proof of citizenship and income class on file. It never stores the income figure. |
| The amount is set by DepEd, reviewed every three years, higher for poor and low-income learners | 4 | Amounts are data by school year. None is built in for SY 2027-28. |
| Government pays the school within 60 days of complete documents | 4 | The receivable shows its age and turns red after day 60. |
| A participating school keeps a separate record of accounts for all government assistance, any tuition increase and its use, open to inspection | 4 | Subsidy credits are their own ledger kind, with their own report. |
| A tuition increase needs one consultation with parents. At least 70% goes to pay and benefits, at least 20% to facilities and operating costs | 4 | A record of the consultation and of how the increase was used. |
| A school may not deny enrolment, attendance, exams, report cards or transfer credentials because the government paid late or in part. Fine: PHP 100,000 to 500,000 | 14(a), 15(b) | An unpaid subsidy never blocks any record. There is no setting to turn that on. |
| Unlawful: reporting fictitious students, or claiming for a learner not enrolled, not attending or not entitled | 14(b)(1) | The checks "billed but not enrolled" and "billed but never attended". |
| Penalty as for estafa, on the guilty officers, and the money is returned | 16 | Findings of this kind are shown first. |
| Salary subsidy for teachers: paid within 60 days after the school year closes, on proof of qualification and actual service | 8(b)(2) | Not built. |

## Open, and why

| Instrument | Needed for | State |
| --- | --- | --- |
| DepEd Order 015, s. 2026 | grading, report cards, awards | Not read. deped.gov.ph is not reachable from the build machine. |
| DepEd Order 009, s. 2026 | three terms, class days, form changes | Not read, same reason. |
| DepEd Order 011, s. 2026 | ESC and voucher rules, billing | Not read, same reason. |
| Official blank SF1 to SF10 | cell by cell comparison | Not obtained. |
| Rules implementing RA 12327 | vouchers from SY 2027-28 | Not issued as far as could be found. |
