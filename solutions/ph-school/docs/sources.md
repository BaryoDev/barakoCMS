# Where each rule comes from

One table per instrument. "Read" says what was actually opened. A rule read in anything but the order
or the law itself is `SecondarySource` in code. The grading rules have their own table in [grading.md](grading.md).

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
| Government pays the school within 60 days of complete documents | 4 | The voucher check says how many days ago the documents of a bill were complete, and by how many days the payment is late. |
| A participating school keeps a separate record of accounts for all government assistance, any tuition increase and its use, open to inspection | 4 | Subsidy credits are their own ledger kind, with their own report. |
| A tuition increase needs one consultation with parents. At least 70% goes to pay and benefits, at least 20% to facilities and operating costs | 4 | A record of the consultation and of how the increase was used. |
| A school may not deny enrolment, attendance, exams, report cards or transfer credentials because the government paid late or in part. Fine: PHP 100,000 to 500,000 | 14(a), 15(b) | An unpaid subsidy never blocks any record. There is no setting to turn that on. |
| Unlawful: reporting fictitious students, or claiming for a learner not enrolled, not attending or not entitled | 14(b)(1) | The checks "billed but not enrolled" and "billed but never attended". |
| Penalty as for estafa, on the guilty officers, and the money is returned | 16 | Findings of this kind are shown first. |
| Salary subsidy for teachers: paid within 60 days after the school year closes, on proof of qualification and actual service | 8(b)(2) | Not built. |

## Open, and why

| Instrument | Needed for | State |
| --- | --- | --- |
| DepEd Order 015, s. 2026 | grading, report cards, awards | The signed order is not read. deped.gov.ph refuses automated visitors (HTTP 403). The owner is asked for the PDF. What copies of it say is in [grading.md](grading.md). |
| DepEd Order 009, s. 2026 | three terms, class days, form changes | The signed order is not read, same reason. What copies of it say is in [grading.md](grading.md). |
| DepEd Order 011, s. 2026 | ESC and voucher rules, billing | Not read, same reason. |
| Official blank SF1, SF2, SF3, SF4, SF7 and SF9, kindergarten to Grade 10 | cell by cell comparison | Not found on the LIS support site. |
| New blanks for the three terms | cell by cell comparison | Not found. The blanks below were drawn for older orders and may be replaced. |
| Rules implementing RA 12327 | vouchers from SY 2027-28 | Not issued as far as could be found. |

## Official blanks obtained

Downloaded on 24 December 2026 from the DepEd LIS support site, https://support.lis.deped.gov.ph. The files are
not kept in this repository.

| Form | For | Note |
| --- | --- | --- |
| SF5 and SF6 | elementary and junior high | The blanks cite DepEd Order 8, s. 2015 |
| SF5K | kindergarten | |
| SF8 | all grades | Has its own formulas |
| SF10-ES and SF10-JHS | elementary, junior high | The JHS file is dated 26 March 2025 |
| SF10-SHS | older senior high curriculum | Has its own formulas |
| SF10 for the strengthened senior high curriculum | senior high | File named v2026_corrected |
| SF1 to SF7 for senior high | senior high | One workbook |
| Enhanced BEEF | enrolment | Word file |

DepEd's 2026 class record for senior high is on the same site. The agent that keeps the hidden test opened it and
reports that it does not follow DepEd Order 15, s. 2026. The people writing the grading code do not open it.
