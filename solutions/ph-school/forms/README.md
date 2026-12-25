# School forms: a guide for the registrar

The system can write your school's data on a copy of the official DepEd blank. It does not draw the form
again. You give it the blank, it fills a copy, and your blank stays as it was.

DepEd has not checked or approved this. Look at every filled form before you sign it.

## Get the blanks

The blanks are not part of this system. Each school gets them from the DepEd LIS support page:
https://support.lis.deped.gov.ph/support/ (under Downloads)

Ask the person who looks after your computers to run this once:

    bash fetch-blanks.sh <folder for the blanks>

It downloads each blank and checks that it is the same file we worked from. If a download does not work,
download that form yourself and run:

    bash fetch-blanks.sh <folder for the blanks> <folder with your downloads>

The system fills only the exact file DepEd put on that page. It compares the whole file before it opens it. If you
open the blank in Excel or Word and save it, it becomes another file, also when you changed nothing. Then the system
says: "This is not the original file from DepEd, or it was opened and saved again. Download it again from the page
below and choose that file without opening it."

A form with one old name or a macro in it can look like a blank. That is why no other file is taken.

If DepEd puts out a new version, the script says MISMATCH and does not keep the file. Tell us. Somebody has to look
at the new file and check the places on the form first.

## Forms that are ready

| Form | For |
| --- | --- |
| SF5 | Promotion |
| SF5-K | Promotion, Kindergarten |
| SF6 | Summary of promotion |
| SF8 | Health and nutrition |
| SF10-ES | Permanent record, elementary |
| SF10-JHS | Permanent record, junior high school |
| SF10-SHS | Permanent record, senior high school, the form before the strengthened curriculum |
| SF10-SHS 2026 | Permanent record, strengthened senior high school |
| SF1-SHS to SF4-SHS, SF5A-SHS, SF5B-SHS, SF6-SHS, SF7-SHS | Senior high school |
| BEEF | Enrollment form, a Word file |
| LIS registry for private schools | A list of learners, made by DepEd for school year 2015-2016 |

## Forms in our own layout

We have not found the official blanks of SF1, SF2, SF3, SF4, SF7 and SF9 for Kindergarten to Grade 10. For these
the system draws a sheet of its own. Each page says that it is the school's own layout and not the official form.
It asks for what the official senior high school form of the same number asks for, without semester, track and
course. Ask your division office whether it takes these sheets before you hand them in.

- SF1 also has mother tongue, ethnic group and learning modality.
- SF2 has five weeks from Monday to Friday and no Saturday. N marks a class day on which the learner was not
  enrolled. That mark is ours: the official form names none.
- SF3 has room for ten books.
- SF4 has one line for each section, and a second sheet with one line for each grade level.
- SF7 has room for six subjects for each teacher.
- SF9 is the report card of this system.

If you have an official blank of one of these forms, send it to us empty. Then the system can fill that one.

The senior high school forms SF1 to SF7 are sheets of one Excel file. A filled copy is that whole file with
only one sheet filled. Print only the sheet you need.

## Learners in the LIS

For school year 2015-2016, DepEd let private schools upload this list. The newer guides show typing on screen.
Nobody has confirmed if upload still works. Ask your division office.

"This list" is the file "LIS for Private Schools and SUCs.xlsx". The picture "Updating on LIS and EBEIS for BOSY (SY
2015-2016)" says: download the form, fill it, and "Upload the completed masterlist in the LIS". It also says that later
updates are done online from 1 September 2015.

On screen, the class comes first, then a search by name, then the learner's record. Several learners can be enrolled at
once by ticking last year's learners. The news on the same site still speaks of encoding: for school year 2026-2027 the
LIS opened for Kindergarten to Grade 10 on 13 July 2026.

Sources, on https://support.lis.deped.gov.ph/support/: LIS Users Manual, chapter 4, Enrolment of Learners; FAQs;
Data Issues Management Facility; Updating on LIS and EBEIS for BOSY (SY 2015-2016); the news on the first page. The
manual is of 2014, so the screens may look different now.

This system never signs in to the LIS. It helps the person who does:

- **A check before you start.** It reads your list and says which learner has something missing or wrong, at which
  place in the list, and what to do. An error is something a DepEd guide says. A warning is something to look at. LIS
  can still refuse a learner the check did not mention. LIS also marks learners whose age it finds too low or too high,
  but no guide says which ages. The check only warns of an age under 3 or over 80. Those limits are ours.
- **One learner under two numbers.** The check also warns when two entries have the same birth date and nearly the same
  name, such as PEÑA and PENA, REYES-CRUZ and REYES CRUZ, or MA. and MARIA.
- **A file.** "LIS for Private Schools and SUCs.xlsx" is a list with 40 learners in each copy. It has school year 2015-2016
  printed on it. Ask your division office before you upload or send it. You can also use it as the list to type from.

About that file:

- The file offers choices in some cells, but its lists are one or two columns off. If you type in it, Excel may refuse
  a right value or offer the wrong list.
- A long name is all there, but the column may not show all of it. Make the column wider if you print.
- The other sheet, for state universities and colleges, stays empty.

## What stays blank, and why

- **Quarter grades on every SF10.** The forms have four quarters, or two in a semester. The school year now
  has three terms, and we do not know yet where DepEd wants the three grades. The system does not guess.
- **Results that come from those grades.** On both senior high school SF10 forms, Excel works out the final
  grade, the average and the action from the quarters. They stay empty while the quarters are empty.
- **Signatures and school seals.** You sign and seal on paper.
- **Names of division and district officials** who review the form.
- **Cells where the form does not say what to write.**

The senior high school forms still speak of two semesters. We did not change them. A term is not a semester, so a
term grade is never written in a box for a semester or a quarter. What each form gets from the records of a school:

| Form | What is filled | What stays empty, and why |
| --- | --- | --- |
| SF5A-SHS | The learners, the subjects that are not passed, Regular or Irregular after the school year, and that table | Semester, status after a semester, and the tables of the 1st and 2nd semester: there are three terms. Course: it is not kept |
| SF5B-SHS | Who passed Grade 11 and Grade 12 in this school, and Y or N for two school years | Learners whose Grade 11 is not on record here. The form says how many. National certificates: they are not kept |
| SF6-SHS | One line for each track and strand, with Regular and Irregular after the school year, and all totals of it | Everything after a semester |
| SF10-SHS 2026 | The learner, and for each year the school, section, school year and adviser | Subjects, tracks and grades. The form asks for them by semester and quarter, and spells subjects in its own way |
| SF10-SHS | The learner | Every block is one semester of the older curriculum, so the blocks stay empty |

SF5A and SF6 print what Regular means: every subject passed in both semesters. We take it as every subject of the
school year. A learner who passed the Summer Remedial Class counts as Regular. One who still has it to take is in no
count. A learner who got no credit for the year because of absences is Irregular. The list of subjects then has only those
with a final grade that did not pass, so it can be empty. The form says how many learners that is about. These are our
reading, and they are marked as open in `docs/grading.md`.

There is no official blank of a report card, SF9, for senior high school among the files on the site. The report card of
this system is the school's own layout there too.

## What you do by hand

- **SF10-SHS 2026, eligibility.** The official file comes with the first button, High School Completer,
  already chosen. Open every copy in Excel and choose the right one.
- **SF2-SHS, tardy learners.** The form wants half of the box shaded. The system writes letters only. Shade
  the boxes yourself.
- **SF10-ES and SF10-JHS, tick boxes for eligibility.** They are drawings. Tick them by hand. The older
  SF10-SHS has boxes in the cells. What a learner finished before is not kept here, so they stay empty. Tick them
  yourself.
- **SF10-SHS 2026, the word NAME.** The form prints it where the teacher of a remedial class goes. The system leaves
  those lines as they are. Write the name there yourself.
- **SF5, SF10-ES and SF10-JHS, page numbers or number of pages.** Write them after printing.
- **BEEF.** Write the school year, the grade level, the 4Ps household number, the track and the strand. The
  parent or guardian signs.

## Places where we changed the form

The official file splits some cells so narrow that a name or a date does not fit. The system joins those cells
into one, and tells you each time. This happens in:

- SF1-SHS: LRN, name, birth date, age, barangay, municipality, mother's name and remarks, in the rows where
  the file splits them.
- SF3-SHS: name, dates and remarks, and four boxes at the top.
- SF5B-SHS: the name, in eight rows.
- SF7-SHS: the third row of the tables of positions.

In SF3-SHS the dates have no year, because the columns are too narrow for it. The form asks for month, day and
year. The system writes the month and day, such as 10/15, and tells you. The school year is at the top.

Some printed text is also written over. SF1-SHS prints the row numbers in the LRN column. The LRN takes the place of
the number.

## Look at these before you print

- **SF4-SHS numbers.** Most columns have room for two digits. Excel shows ### or a rounded number when a
  number does not fit. The system tells you where. Make the column wider in your copy, or write the number by hand.
- **BEEF.** Print it from Microsoft Word on a computer that has the font Arial Narrow. Without that font, or in
  another program, the lines and boxes of the form move. We could only look at it in LibreOffice, so check the
  first one. A name with more letters than boxes is left out, and the system tells you.
- **SF8 row numbers.** The numbers start at 2 for boys and at 3 for girls. The official file counts them that way
  with its own formula, and we left it as it is.
- **A second copy.** When a class has more learners than the form has rows, you get another copy. The totals
  are on the last one. More books, subjects or school years than the form has room for are not written, and
  the system tells you.
- **What the form has no box for.** When a learner has something the form has no box for, the system tells you. The
  older SF10-SHS, for example, has no box for a name extension such as III. Write it by hand after the name.

## Personal data

- A filled form holds personal data of learners, or of your staff in the case of SF7. Keep it as you keep the
  paper form.
- SF7 allows a tax number (TIN) in place of the employee number. Use the employee number. A TIN on a shared
  form is not needed.
- Some official files came with things another person left in them, such as a name, an address or old numbers.
  The system takes out the ones we found in every copy it fills, and all the file details, such as author, title and
  company. They are still in the blank you downloaded, so do not
  pass the blank on.
- Some official files have hidden sheets. The form needs them, so they stay, with the names they have.
