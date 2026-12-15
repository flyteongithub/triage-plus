# Contributing

Run `dotnet test` before and after your change. `TriagePlus.Core` tests run anywhere; collecting needs Windows, ideally as admin.

Rules, because the report is only useful if it can be trusted:

- Collecting only reads. Nothing a check runs may change the PC.
- A check that fails or times out notes what's missing and the rest of the report carries on.
- Findings are leads, not verdicts. Say what was seen and what to check, in short plain English.
- One finding per problem: group repeats instead of listing them one by one.
- Judge numbers against context (load, the device's own limits), not a single fixed threshold.
- New parsing or health rules in `TriagePlus.Core` get a test.

To check the window, run `TriagePlus.exe --render-to <folder>`; CI does the same and uploads the pictures.
