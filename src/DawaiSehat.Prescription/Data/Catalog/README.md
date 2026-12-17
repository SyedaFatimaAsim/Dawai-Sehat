# Medicine catalog (medicines.csv)

**Status: drafted by Claude from general knowledge. NOT medically reviewed.**
The owner must review the names and strengths before the catalog is used for real patients.
A wrong row can make the matching step suggest a wrong medicine, so every item still needs the caregiver's confirmation.

## Format

UTF-8, one header line, then one row per product:

```
brand_name,generic_name,strength,form
Panadol,Paracetamol,500 mg,Tablet
```

- All four columns are required and not empty. Limits: brand and generic 200 characters, strength and form 50.
- One row per brand + generic + strength + form. A duplicate stops the seed and the error names the line number.
- A doctor may write only the generic name: add a row where `brand_name` is the generic name (for example `Metformin,Metformin,500 mg,Tablet`).
- If a field contains a comma, put it in double quotes. A quote inside quotes is written twice.

## How to add or change rows

1. Edit `medicines.csv` (this file is built into the program).
2. Run `dotnet run --project src/DawaiSehat.Prescription -- --seed-catalog` (see `docs/run-locally.md`).
   The seed is safe to run again: it adds new rows and updates changed ones. A row whose text changed gets a new embedding.
3. A row you delete from the CSV is NOT deleted from the database (a prescription draft may point to it).
