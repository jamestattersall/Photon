using System.Text;
using Serilog;

namespace DemoBuilder;

/// <summary>Generates the patients, one seeded <see cref="Random"/> each, so a patient doesn't change when others are added.</summary>
public sealed class PatientGenerator(DemoSettings settings, DateOnly end, DemoMetadata meta)
{
    public IEnumerable<PatientData> Generate()
    {
        DateOnly start = end.AddYears(-settings.Years);
        var ids = new IdentifierSource(settings.Seed);
        for (int i = 0; i < settings.Patients; i++)
        {
            var random = new Random(unchecked(settings.Seed * 1_000_003 + i * 7_919));
            yield return new PatientBuilder(i + 1, random, start, end, meta, ids).Build();
            if ((i + 1) % 25 == 0 || i + 1 == settings.Patients)
                Log.Information("  {Done}/{Total} patients", i + 1, settings.Patients);
        }
    }
}

/// <summary>Unique hospital and NHS numbers (NHS numbers in the 999 test range, with a valid check digit).</summary>
public sealed class IdentifierSource(int seed)
{
    private readonly HashSet<string> nhsNumbers = [];
    private readonly Random random = new(seed);
    private int letters;

    // 7919 is prime, so (n * 7919) mod 900000 never repeats for n below 900000
    public static string HospitalNo(int n, int seed) => (100_000 + ((long)n * 7_919 + (long)seed * 104_729) % 900_000).ToString();

    public string NhsNo()
    {
        while (true)
        {
            string nine = "999" + random.Next(0, 1_000_000).ToString("D6");
            int sum = 0;
            for (int i = 0; i < 9; i++) sum += (nine[i] - '0') * (10 - i);
            int check = 11 - sum % 11;
            if (check == 11) check = 0;
            if (check == 10) continue;   // not a valid number
            string nhs = $"{nine[..3]} {nine[3..6]} {nine[6..]}{check}";
            if (nhsNumbers.Add(nhs)) return nhs;
        }
    }

    public int NextLetter() => ++letters;
}

/// <summary>A drug taken from Start to Stop (null: still taking it).</summary>
internal sealed record DrugEpisode(string Drug, string Dose, string Frequency, string Route, DateOnly Start, DateOnly? Stop);

internal sealed record LabResult(DateOnly Date, double Creatinine, double? Egfr, double Potassium, double Urea, double Hb,
    double Phosphate, double Calcium, double Albumin);

internal sealed record Prescription(DateOnly Date, int Minutes, double DryWeight, int BloodFlow, string Dialyser, bool Hdf,
    string Access, bool Line, string Anticoagulant, bool Buttonhole);

/// <summary>
/// One fictional patient. A patient is either on haemodialysis for the whole period, reaches
/// dialysis during it, or attends the kidney clinic only; their results, clinic letters,
/// admissions, drugs and dialysis follow from that course.
/// </summary>
internal sealed class PatientBuilder(int id, Random r, DateOnly start, DateOnly end, DemoMetadata m, IdentifierSource ids)
{
    private PatientData p = null!;
    private bool male;
    private DateOnly dob;
    private Clinician consultant = null!;
    private PrimaryDisease disease = null!;
    private readonly List<Comorbidity> comorbidities = [];
    private bool diabetic;
    private DateOnly firstContact, observeFrom;
    private DateOnly? hdStart;
    private double egfrStart, egfrSlope;   // CKD: eGFR at observeFrom and its change per year
    private double weight, height, systolic, diastolic, hdCreatinine, hdUrea;
    private string unit = "";
    private string[] sessionDays = [];
    private int shift;
    private readonly List<(DateOnly From, DateOnly To)> admissions = [];
    private readonly List<DrugEpisode> drugs = [];
    private readonly List<LabResult> labs = [];
    private readonly List<Prescription> prescriptions = [];

    public PatientData Build()
    {
        male = Chance(0.58);
        int ageAtEnd = (int)Math.Clamp(Normal(64, 13), 30, 92);
        dob = end.AddYears(-ageAtEnd).AddDays(-r.Next(0, 365));
        string forenames = Pick(male ? FakeData.MaleForenames : FakeData.FemaleForenames);
        if (Chance(0.3))
        {
            string middle = Pick(male ? FakeData.MaleForenames : FakeData.FemaleForenames);
            if (middle != forenames) forenames += " " + middle;   // not "Colin Colin"
        }
        p = new PatientData
        {
            Id = id,
            Surname = Pick(FakeData.Surnames),
            Forenames = forenames,
            HospitalNo = IdentifierSource.HospitalNo(id, 0),
            NhsNo = ids.NhsNo(),
        };
        consultant = Pick(FakeData.Consultants);

        ChooseCourse();
        ChooseDiseases();
        weight = Math.Clamp(male ? Normal(82, 14) : Normal(70, 14), 45, 140);
        height = Math.Clamp(male ? Normal(175, 7) : Normal(162, 7), 145, 200);
        systolic = Normal(140, 14);
        diastolic = Normal(78, 8);

        Admissions();
        Drugs();
        Dialysis();
        Clinics();
        DiagnosisList();
        Allergies();
        Identity();
        return p;
    }

    // ---------------------------------------------------------------- course

    private void ChooseCourse()
    {
        double kind = r.NextDouble();
        DateOnly adult = dob.AddYears(18);
        if (kind < 0.50)          // on haemodialysis, started before or during the period
        {
            hdStart = Between(start.AddYears(-3), end.AddMonths(-6));
            firstContact = hdStart.Value.AddDays(-r.Next(365, 365 * 6));
        }
        else if (kind < 0.65)     // reaches dialysis during the period
        {
            firstContact = Between(start.AddYears(-2), start.AddDays((end.DayNumber - start.DayNumber) / 2));
            DateOnly earliest = Max(firstContact.AddYears(1), start.AddMonths(6));
            hdStart = earliest < end.AddMonths(-3) ? Between(earliest, end.AddMonths(-3)) : null;
        }
        else                      // kidney clinic only
        {
            firstContact = Between(start.AddYears(-5), end.AddYears(-1));
        }

        firstContact = Max(firstContact, adult);
        if (hdStart.HasValue && hdStart.Value < firstContact.AddMonths(6)) hdStart = firstContact.AddMonths(6);
        if (hdStart.HasValue && hdStart.Value > end.AddMonths(-1)) hdStart = null;
        observeFrom = Max(start, firstContact);

        if (hdStart.HasValue && hdStart.Value > observeFrom)
        {
            // falls steadily to about 8 by the start of dialysis
            egfrStart = Uniform(16, 30);
            egfrSlope = (8.5 - egfrStart) / Years(observeFrom, hdStart.Value);
        }
        else
        {
            egfrStart = Uniform(14, 50);
            egfrSlope = -Uniform(0.3, 4.0);
        }
    }

    private void ChooseDiseases()
    {
        double pick = r.NextDouble() * FakeData.PrimaryDiseases.Sum(d => d.Weight);
        disease = FakeData.PrimaryDiseases.First(d => (pick -= d.Weight) <= 0 || d == FakeData.PrimaryDiseases[^1]);
        diabetic = disease.Diabetic || Chance(0.08);

        if (disease.Edta == "72" || Chance(0.8)) comorbidities.Add(FakeData.Hypertension);
        if (diabetic) comorbidities.Add(FakeData.Diabetes);
        if (Chance(diabetic ? 0.35 : 0.2)) comorbidities.Add(FakeData.Ihd);
        if (Chance(0.07)) comorbidities.Add(FakeData.Stroke);
        if (Chance(0.10)) comorbidities.Add(FakeData.Gout);
    }

    private bool OnHd(DateOnly d) => hdStart.HasValue && d >= hdStart.Value;

    private double Egfr(DateOnly d) => Math.Max(7, egfrStart + egfrSlope * Years(observeFrom, d) + Normal(0, 1.5));

    private int AgeAt(DateOnly d) => d.Year - dob.Year - (d < dob.AddYears(d.Year - dob.Year) ? 1 : 0);

    // MDRD: eGFR = 175 x (creatinine/88.4)^-1.154 x age^-0.203 (x 0.742 for women), solved for creatinine
    private double CreatinineFor(double egfr, DateOnly d) =>
        88.4 * Math.Pow(egfr / (175 * Math.Pow(AgeAt(d), -0.203) * (male ? 1 : 0.742)), -1 / 1.154);

    // ---------------------------------------------------------------- admissions

    private void Admissions()
    {
        double hdYears = hdStart.HasValue ? Years(Max(hdStart.Value, observeFrom), end) : 0;
        double ckdYears = Years(observeFrom, hdStart.HasValue ? Min(hdStart.Value, end) : end);
        int count = Poisson(hdYears * 0.6 + Math.Max(0, ckdYears) * 0.15);
        for (int i = 0; i < count; i++)
        {
            for (int attempt = 0; attempt < 10; attempt++)
            {
                DateOnly from = Between(observeFrom, end.AddDays(-20));
                DateOnly to = from.AddDays(2 + r.Next(0, 12));
                if (admissions.Any(a => from <= a.To.AddDays(14) && to >= a.From.AddDays(-14))) continue;
                admissions.Add((from, to));
                AddAdmission(from, to);
                break;
            }
        }
    }

    private void AddAdmission(DateOnly from, DateOnly to)
    {
        bool hd = OnHd(from);
        var reason = Pick(hd ? FakeData.HdAdmissions : FakeData.CkdAdmissions);
        string hospital = Chance(0.7) ? "NGH" : "SGH";
        string ward = r.Next(10, 60).ToString();
        string doctor = Pick(FakeData.JuniorDoctors);
        string[] history = Wrap(reason.History, 56);
        int followUp = r.Next(2, 7);

        var summary = new StringBuilder();
        summary.AppendLine($"Admitted {from:dd/MM/yyyy} to ward {ward}, {hospital}. Discharged {to:dd/MM/yyyy}.");
        summary.AppendLine();
        summary.AppendLine($"Presenting complaint: {reason.Detail}.");
        summary.AppendLine($"Background: {disease.Text}{(hd ? $", on haemodialysis since {hdStart:MM/yyyy}" : "")}.");
        if (comorbidities.Count > 0) summary.AppendLine($"Other conditions: {string.Join(", ", comorbidities.Select(c => c.Short))}.");
        summary.AppendLine();
        summary.AppendLine(reason.History);
        summary.AppendLine();
        summary.AppendLine($"Diagnosis: {reason.Diagnosis}.");
        summary.AppendLine($"Plan: {reason.Plan}. Follow-up in the {(hd ? "dialysis" : "nephrology")} clinic in {followUp} weeks.");
        summary.AppendLine();
        summary.AppendLine(doctor);
        summary.AppendLine("(Fictional demonstration data)");

        p.Add(T.Admissions)
            .Set(A.AdDate, from).Set(A.AdDischarged, to)
            .Set(A.AdHospital, m.Lookup(A.AdHospital, hospital)).Set(A.AdWard, ward)
            .Set(A.AdReason1, reason.Reason).Set(A.AdReason2, reason.Detail)
            .Set(A.AdFinal1, reason.Diagnosis).Set(A.AdFinal2, Chance(0.3) ? "Anaemia of CKD" : null)
            .Set(A.AdSummary, new LongText(summary.ToString()))
            .Set(A.AdPlan1, reason.Plan).Set(A.AdPlan2, "Repeat bloods at next " + (hd ? "dialysis" : "clinic visit"))
            .Set(A.AdOutcome, m.Lookup(A.AdOutcome, "Discharged, home with follow-up"))
            .Set(A.AdClinicType, m.Lookup(A.AdClinicType, hd ? "Dialysis" : "Nephrology"))
            .Set(A.AdClinicLocation, m.Lookup(A.AdClinicLocation, hospital))
            .Set(A.AdFollowUpIn, followUp).Set(A.AdFollowUpUnit, m.Lookup(A.AdFollowUpUnit, "Weeks"))
            .Set(A.AdDoctor, doctor)
            .Set(A.AdCurrentWard, ward).Set(A.AdBed, "B" + r.Next(1, 9))
            .Set(A.AdHistory1, history.ElementAtOrDefault(0)).Set(A.AdHistory2, history.ElementAtOrDefault(1));
    }

    private bool InHospital(DateOnly d) => admissions.Any(a => d >= a.From && d <= a.To);

    // ---------------------------------------------------------------- drugs

    private void Drugs()
    {
        DateOnly? hd = hdStart;
        DateOnly from = firstContact;
        bool hypertensive = comorbidities.Contains(FakeData.Hypertension);

        if (hypertensive)
        {
            if (Chance(0.4))
            {
                DateOnly change = Between(from, end);
                Drug("Amlodipine", "5mg", "1x/day", "Oral", from, change);
                Drug("Amlodipine", "10mg", "1x/day", "Oral", change, null);
            }
            else Drug("Amlodipine", "5mg", "1x/day", "Oral", from, null);
            Drug("Ramipril", "2.5mg", "1x/day", "Oral", from, hd);
        }
        if (Chance(0.7)) Drug("Atorvastatin", "20mg", "Nocte", "Oral", from.AddDays(r.Next(0, 200)), null);
        if (Chance(0.4)) Drug("Omeprazole", "20mg", "O mane", "Oral", Between(from, end), null);
        if (diabetic)
        {
            if (Chance(0.5)) Drug("Linagliptin", "5mg", "1x/day", "Oral", from, null);
            else Drug("Insulin glargine", "20u", "Nocte", "S.C.", from, null);
        }
        if (comorbidities.Contains(FakeData.Ihd))
        {
            Drug("Aspirin", "75mg", "1x/day", "Oral", from, null);
            Drug("Bisoprolol", "2.5mg", "1x/day", "Oral", from, null);
        }
        if (comorbidities.Contains(FakeData.Gout)) Drug("Allopurinol", "100mg", "1x/day", "Oral", from, null);

        // late CKD
        DateOnly? late = FirstDateWithEgfrBelow(20);
        if (late.HasValue)
        {
            Drug("Sodium bicarbonate", "500mg", "2x/day", "Oral", late.Value, hd);
            Drug("Furosemide", "80mg", "1x/day", "Oral", late.Value, null);
            if (!hd.HasValue || late.Value < hd.Value)
                Drug("Darbepoetin alfa", "30mcg", "F'nght", "S.C.", late.Value.AddMonths(2), hd);
        }

        if (hd.HasValue)
        {
            DateOnly h = hd.Value;
            Drug("Alfacalcidol", "0.5mcg", "3xweek", "Oral", h, null);
            if (Chance(0.6)) Drug("Sevelamer", "800mg", "3x/day", "Oral", h.AddMonths(1), null);
            else Drug("Calcium acetate", "950mg", "3x/day", "Oral", h.AddMonths(1), null);
            Drug("Darbepoetin alfa", "40mcg", "Weekly", "I.V.", h, null);
            Drug("Iron sucrose", "100mg", "Mnthly", "I.V.", h.AddMonths(1), null);
            if (Chance(0.3))
            {
                comorbidities.Add(FakeData.Hyperparathyroidism);
                Drug("Cinacalcet", "30mg", "1x/day", "Oral", h.AddMonths(r.Next(6, 30)), null);
            }
        }

        foreach (var d in drugs)
        {
            p.Add(T.Drugs)
                .Set(A.DrStart, d.Start).Set(A.DrStop, d.Stop)
                .Set(A.DrDrug, d.Drug).Set(A.DrDose, d.Dose)
                .Set(A.DrFrequency, m.Lookup(A.DrFrequency, d.Frequency)).Set(A.DrRoute, m.Lookup(A.DrRoute, d.Route))
                .Set(A.DrDoctor, consultant.Code).Set(A.DrStoppedBy, d.Stop.HasValue ? consultant.Code : null);
        }
    }

    private void Drug(string drug, string dose, string frequency, string route, DateOnly from, DateOnly? to)
    {
        if (from > end) return;
        if (to.HasValue && (to.Value <= from || to.Value > end)) to = to.Value > end ? null : from.AddDays(1);
        drugs.Add(new(drug, dose, frequency, route, from, to));
    }

    private DateOnly? FirstDateWithEgfrBelow(double level)
    {
        DateOnly stop = hdStart ?? end;
        for (DateOnly d = observeFrom; d < stop; d = d.AddMonths(1))
            if (egfrStart + egfrSlope * Years(observeFrom, d) < level) return d;
        return null;
    }

    private IEnumerable<DrugEpisode> DrugsOn(DateOnly d) => drugs.Where(x => x.Start <= d && (x.Stop is null || x.Stop > d));

    // ---------------------------------------------------------------- dialysis

    private void Dialysis()
    {
        if (!hdStart.HasValue) return;
        DateOnly hd = hdStart.Value;
        unit = Pick(FakeData.DialysisUnits);
        sessionDays = Chance(0.5) ? ["Mon", "Wed", "Fri"] : ["Tue", "Thu", "Sat"];
        shift = r.Next(1, 4);

        // prescriptions: at the start, then changed every 6 to 18 months
        bool line = Chance(0.35);
        string fistula = Pick(new[] { "Lt Wrist Fistula", "Lt Forearm Fistula", "Lt Elbow Fistula", "Rt Wrist Fistula", "Lt Upperarm Fistula" });
        string dialyser = Pick(new[] { "FX800", "FX1000", "Cordiax 800", "Rexeed 21AX" });
        bool hdf = Chance(0.3);
        double dryWeight = weight;
        bool buttonhole = Chance(0.2);
        for (DateOnly d = hd; d <= end; d = d.AddDays(r.Next(180, 540)))
        {
            if (d > hd)
            {
                dryWeight = Math.Round(dryWeight + Normal(0, 1.2), 1);
                if (line && Chance(0.7)) line = false;           // fistula now in use
                if (!hdf && Chance(0.25)) hdf = true;
            }
            var rx = new Prescription(d, Chance(0.8) ? 240 : Pick(new[] { 210, 270 }), dryWeight, r.Next(6, 9) * 50,
                dialyser, hdf, line ? "Rt Tunnelled Jugular Line" : fistula, line, Chance(0.85) ? "Heparin" : "Tinzaparin", buttonhole);
            prescriptions.Add(rx);
            AddPrescription(rx);
        }

        // sessions from the start of dialysis (or of the period), with monthly bloods on the first of each month
        DateOnly first = Max(hd, start);
        int lastBloodsMonth = -1;
        DateOnly previous = first.AddDays(-2);
        for (DateOnly d = first; d <= end; d = d.AddDays(1))
        {
            if (!sessionDays.Contains(d.DayOfWeek.ToString()[..3]) || InHospital(d) || Chance(0.02)) continue;
            var rx = prescriptions.Last(x => x.Date <= d);
            TimeOnly startTime = new TimeOnly(shift switch { 1 => 7, 2 => 12, _ => 17 }, 0).AddMinutes(r.Next(0, 7) * 5);
            AddSession(d, rx, startTime, d.DayNumber - previous.DayNumber >= 3);
            previous = d;
            int month = d.Year * 12 + d.Month;
            if (month != lastBloodsMonth)
            {
                lastBloodsMonth = month;
                AddLabs(d, startTime);
            }
        }
    }

    private void AddPrescription(Prescription rx)
    {
        string[] shifts = sessionDays.Select(s => s.ToUpperInvariant() + shift).ToArray();
        p.Add(T.HdPrescription)
            .Set(A.RxDate, rx.Date).Set(A.RxMins, rx.Minutes).Set(A.RxDryWeight, rx.DryWeight).Set(A.RxBloodFlow, rx.BloodFlow)
            .Set(A.RxDialyser, m.Lookup(A.RxDialyser, rx.Dialyser))
            .Set(A.RxTherapy, m.Lookup(A.RxTherapy, rx.Hdf ? "HDF" : "HD(one pump)"))
            .Set(A.RxDialysate, m.Lookup(A.RxDialysate, "A224"))
            .Set(A.RxSodium, "138").Set(A.RxBicarbonate, "32").Set(A.RxTemperature, 36.0 + r.Next(0, 3) * 0.5)
            .Set(A.RxDialysateFlow, rx.Hdf ? 600 : 500)
            .Set(A.RxBm, m.Lookup(A.RxBm, diabetic ? "Start/End" : "No"))
            .Set(A.RxNeedle, rx.Line ? null : m.Lookup(A.RxNeedle, rx.Buttonhole ? "Buttonhole" : "Standard"))
            .Set(A.RxNeedleArt, rx.Line ? null : m.Lookup(A.RxNeedleArt, "15g"))
            .Set(A.RxNeedleVen, rx.Line ? null : m.Lookup(A.RxNeedleVen, "15g"))
            .Set(A.RxLock1, rx.Line ? 1.9 : null).Set(A.RxLock2, rx.Line ? 2.0 : null)
            .Set(A.RxLockSolution, rx.Line ? m.Lookup(A.RxLockSolution, "Heparin 5000 units/ml") : null)
            .Set(A.RxCleaning, m.Lookup(A.RxCleaning, "ChloraPrep"))
            .Set(A.RxAnticoagulant, m.Lookup(A.RxAnticoagulant, rx.Anticoagulant))
            .Set(A.RxHeparinLoad, rx.Anticoagulant == "Heparin" ? 1000 + r.Next(0, 3) * 500 : 3500)
            .Set(A.RxHeparinHourly, rx.Anticoagulant == "Heparin" ? 500 + r.Next(0, 3) * 250 : null)
            .Set(A.RxStopTime, rx.Anticoagulant == "Heparin" ? 60 : null)
            .Set(A.RxShift1, m.Lookup(A.RxShift1, shifts[0])).Set(A.RxShift2, m.Lookup(A.RxShift2, shifts[1]))
            .Set(A.RxShift3, m.Lookup(A.RxShift3, shifts[2])).Set(A.RxPerWeek, 3)
            .Set(A.RxCuff, m.Lookup(A.RxCuff, weight > 100 ? "Large" : "Medium"))
            .Set(A.RxAccess1, m.Lookup(A.RxAccess1, rx.Access))
            .Set(A.RxNote, rx.Date == hdStart ? "Started haemodialysis" : Pick(new[] { "", "", "Target weight reviewed", "Prescription reviewed in clinic" }));

        string[] days = ["Mon", "Tue", "Wed", "Thu", "Fri", "Sat", "Sun"];
        var schedule = p.Add(T.Schedule)
            .Set(A.SchDate, rx.Date).Set(A.SchMins, rx.Minutes).Set(A.SchDialyser, rx.Dialyser.Replace("Cordiax ", "CX").Replace("Rexeed ", "RX"))
            .Set(A.SchBloodFlow, rx.BloodFlow).Set(A.SchDialysateFlow, rx.Hdf ? 600 : 500)
            .Set(A.SchTargetDay, m.Lookup(A.SchTargetDay, sessionDays[0].ToUpperInvariant()));
        for (int i = 0; i < 7; i++)
        {
            bool on = sessionDays.Contains(days[i]);
            schedule.Set(A.SchDays[i], m.Lookup(A.SchDays[i], on ? "ON" : "OFF"));
            if (on) schedule.Set(A.SchTimes[i], new TimeOnly(shift switch { 1 => 7, 2 => 12, _ => 17 }, 0));
        }
    }

    private void AddSession(DateOnly d, Prescription rx, TimeOnly startTime, bool afterGap)
    {
        double gain = Math.Round(Math.Clamp(Normal(afterGap ? 2.3 : 1.7, 0.6), 0.2, 4.5), 1);
        int minutes = rx.Minutes - (Chance(0.1) ? r.Next(1, 4) * 10 : 0);
        double litres = Math.Round(rx.BloodFlow * minutes / 1000.0 * Uniform(0.92, 1.0), 1);
        string machine = "M" + r.Next(1, 31).ToString("D2");
        double lyingSys = Math.Round(systolic + gain * 4 + Normal(0, 14));

        p.Add(T.HdRecord)
            .Set(A.HdDate, d).Set(A.HdMachine, machine).Set(A.HdVolume, litres)
            .Set(A.HdDialyser, m.Lookup(A.HdDialyser, rx.Dialyser))
            .Set(A.HdDiffTime, new TimeOnly(minutes / 60, minutes % 60))
            .Set(A.HdType, m.Lookup(A.HdType, rx.Hdf ? "HDF" : "HD"))
            .Set(A.HdLocation, m.Lookup(A.HdLocation, unit))
            .Set(A.HdStart, startTime).Set(A.HdEnd, startTime.AddMinutes(minutes + 10))
            .Set(A.HdFiltered, rx.Hdf ? Math.Round(Uniform(19, 26), 1) : null);

        p.Add(T.FlowSheet)
            .Set(A.FsDate, d).Set(A.FsTime, startTime)
            .Set(A.FsLyingSys, lyingSys).Set(A.FsLyingDia, Math.Round(diastolic + Normal(0, 8)))
            .Set(A.FsStandSys, lyingSys - r.Next(0, 16)).Set(A.FsStandDia, Math.Round(diastolic - r.Next(0, 8) + Normal(0, 6)))
            .Set(A.FsWeight, Math.Round(rx.DryWeight + gain, 1)).Set(A.FsGain, gain)
            .Set(A.FsLitres, litres).Set(A.FsMachine, machine)
            .Set(A.FsBm, diabetic ? Math.Round(Uniform(5, 13), 1) : null);
    }

    // ---------------------------------------------------------------- results

    private void AddLabs(DateOnly d, TimeOnly time)
    {
        bool hd = OnHd(d);
        double? egfr = hd ? null : Egfr(d);
        if (hd && hdCreatinine == 0) { hdCreatinine = Uniform(550, 950); hdUrea = Uniform(15, 27); }

        double creatinine = Math.Round(hd ? hdCreatinine * Uniform(0.9, 1.1) : CreatinineFor(egfr!.Value, d));
        double urea = Math.Round(hd ? hdUrea * Uniform(0.85, 1.15) : Math.Max(4, creatinine / 22 + Normal(0, 1.5)), 1);
        double k = Math.Round(Math.Clamp(hd ? Normal(5.2, 0.5) : 4.3 + (40 - egfr!.Value) * 0.03 + Normal(0, 0.3), 3.2, 7.2), 1);
        double bicarbonate = Math.Round(hd ? Normal(22, 2) : 26 - Math.Max(0, 40 - egfr!.Value) * 0.15 + Normal(0, 1.5));
        double phosphate = Math.Round(Math.Max(0.6, hd ? Normal(1.6, 0.35) : 1.0 + Math.Max(0, 40 - egfr!.Value) * 0.02 + Normal(0, 0.15)), 2);
        double albumin = Math.Round(Normal(hd ? 36 : 39, 3));
        double calcium = Math.Round(Normal(2.35, 0.08), 2);
        double hb = Math.Round(Math.Clamp(hd ? Normal(110, 9) : 128 - Math.Max(0, 45 - egfr!.Value) * 0.9 + (male ? 8 : 0) + Normal(0, 6), 70, 170));

        p.Add(T.UE)
            .Set(A.UeDate, d).Set(A.UeTime, time)
            .Set(A.Na, Math.Round(Normal(139, 2.5))).Set(A.K, k).Set(A.Cl, Math.Round(Normal(102, 3)))
            .Set(A.Hco3, bicarbonate).Set(A.Urea, urea).Set(A.Creat, creatinine)
            .Set(A.Bili, Math.Round(Uniform(4, 16))).Set(A.Alt, Math.Round(Uniform(9, 38)))
            .Set(A.Alp, Math.Round(hd ? Normal(140, 40) : Normal(95, 25)))
            .Set(A.TotalProtein, Math.Round(Normal(69, 4))).Set(A.Albumin, albumin)
            .Set(A.Calcium, calcium).Set(A.UnadjCalcium, Math.Round(calcium - 0.02 * (40 - albumin), 2))
            .Set(A.Phosphate, phosphate);

        double rbc = Math.Round(hb / 30 * Uniform(0.95, 1.05), 2);
        double retPct = Math.Round(Uniform(0.5, 2.2), 1);
        double neut = Math.Round(Uniform(2.2, 6.8), 1), lymph = Math.Round(Uniform(0.9, 2.8), 1);
        double mono = Math.Round(Uniform(0.2, 0.8), 1), eos = Math.Round(Uniform(0.05, 0.45), 2), baso = Math.Round(Uniform(0.01, 0.08), 2);
        p.Add(T.FBC)
            .Set(A.FbcDate, d).Set(A.FbcTime, time)
            .Set(A.Hb, hb).Set(A.Wbc, Math.Round(neut + lymph + mono + eos + baso, 1)).Set(A.Platelets, Math.Round(Normal(240, 55)))
            .Set(A.Mcv, Math.Round(Normal(92, 4))).Set(A.Hct, Math.Round(hb * 0.3)).Set(A.Rbc, rbc)
            .Set(A.RetPct, retPct).Set(A.RetAbs, Math.Round(rbc * retPct * 10)).Set(A.Hypochromic, Math.Round(Uniform(0.5, 8), 1))
            .Set(A.Neut, neut).Set(A.Lymph, lymph).Set(A.Mono, mono).Set(A.Eos, eos).Set(A.Baso, baso);

        labs.Add(new(d, creatinine, egfr.HasValue ? Math.Round(egfr.Value) : null, k, urea, hb, phosphate, calcium, albumin));
    }

    // ---------------------------------------------------------------- clinics

    private void Clinics()
    {
        DateOnly d = observeFrom.AddDays(r.Next(0, 60));
        while (d <= end)
        {
            if (d.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday) d = d.AddDays(2);
            if (d > end) break;
            if (!InHospital(d)) AddClinic(d);
            d = d.AddDays(OnHd(d) ? r.Next(160, 200) : r.Next(80, 150));
        }
    }

    private void AddClinic(DateOnly d)
    {
        bool hd = OnHd(d);
        var appointment = new TimeOnly(9, 0).AddMinutes(r.Next(0, 16) * 15);
        var arrived = appointment.AddMinutes(r.Next(-20, 15));
        var seen = (arrived > appointment ? arrived : appointment).AddMinutes(r.Next(5, 45));
        var departed = seen.AddMinutes(r.Next(15, 35));
        if (!hd) AddLabs(d, seen.AddMinutes(25));

        var rx = hd ? prescriptions.LastOrDefault(x => x.Date <= d) : null;
        weight = Math.Clamp(weight + Normal(0, 0.8), 40, 150);
        double clinicWeight = Math.Round(rx != null ? rx.DryWeight + Uniform(0.5, 2) : weight, 1);
        double sys = Math.Round(systolic + Normal(0, 12)), dia = Math.Round(diastolic + Normal(0, 7));

        p.Add(T.Clinic)
            .Set(A.ClDate, d).Set(A.ClAppt, "Y").Set(A.ClApptTime, appointment).Set(A.ClArrived, arrived)
            .Set(A.ClSeen, seen).Set(A.ClSeenBy, m.Lookup(A.ClSeenBy, "OUTP")).Set(A.ClDeparted, departed)
            .Set(A.ClComment, Pick(FakeData.ClinicComments));

        p.Add(T.Vitals)
            .Set(A.VsDate, d).Set(A.VsTime, seen)
            .Set(A.Weight, clinicWeight)
            .Set(A.Systolic, sys).Set(A.Diastolic, dia)
            .Set(A.IdealWeight, rx?.DryWeight);

        // labs are added out of date order (dialysis bloods before clinic bloods), so take the latest by date
        var lab = labs.Where(l => l.Date <= d).MaxBy(l => l.Date);
        string clinic = hd ? "Dialysis Clinic" : lab?.Egfr < 15 ? "Low Clearance Clinic" : "Nephrology Clinic";
        string prefix = hd ? "dc" : clinic.StartsWith("Low") ? "lc" : "nc";
        DateOnly letterDate = d.AddDays(r.Next(0, 6));
        if (letterDate > end) letterDate = end;
        p.Add(T.Letters)
            .Set(A.LtDate, letterDate).Set(A.LtTime, new TimeOnly(r.Next(14, 18), r.Next(0, 4) * 15))
            .Set(A.LtType, m.Lookup(A.LtType, clinic))
            .Set(A.LtName, prefix + ids.NextLetter().ToString("D6"))
            .Set(A.LtText, new LongText(Letter(d, letterDate, clinic, clinicWeight, sys, dia, rx, lab)));
    }

    private string Letter(DateOnly seen, DateOnly date, string clinic, double clinicWeight, double sys, double dia, Prescription? rx, LabResult? lab)
    {
        string gp = Pick(FakeData.GeneralPractitioners);
        string pronoun = male ? "him" : "her", subject = male ? "He" : "She";
        var s = new StringBuilder();
        s.AppendLine($"{date:dd MMMM yyyy}");
        s.AppendLine();
        s.AppendLine(gp);
        s.AppendLine(Pick(FakeData.Practices));
        s.AppendLine();
        s.AppendLine($"Dear {gp[..2]} {gp.Split(' ')[^1]},");
        s.AppendLine();
        s.AppendLine($"Re: {p.Forenames} {p.Surname}, DOB {dob:dd/MM/yyyy}, Hospital No {p.HospitalNo}, NHS No {p.NhsNo}");
        s.AppendLine($"{clinic}, seen {seen:dd/MM/yyyy}");
        s.AppendLine();
        s.AppendLine("Diagnoses:");
        s.AppendLine($"  1. {disease.Text}");
        int n = 2;
        foreach (var c in comorbidities) s.AppendLine($"  {n++}. {c.Short}");
        if (rx != null) s.AppendLine($"  {n}. Haemodialysis since {hdStart:MMMM yyyy}, {string.Join("/", sessionDays)}, {rx.Minutes / 60.0:0.#} hours, via {AccessText(rx.Access)}");
        s.AppendLine();

        if (rx != null)
            s.AppendLine($"I reviewed {pronoun} in the dialysis clinic. {subject} is managing well on haemodialysis at the {unit} unit. " +
                $"Target weight is {rx.DryWeight:0.0} kg and recent interdialytic weight gains have been acceptable.");
        else if (clinic.StartsWith("Low"))
            s.AppendLine($"I reviewed {pronoun} in the low clearance clinic. Kidney function has declined further and we discussed " +
                "preparation for dialysis, including vascular access and the transplant work-up.");
        else
            s.AppendLine($"I reviewed {pronoun} in the kidney clinic. {subject} feels reasonably well. Kidney function " +
                $"{(egfrSlope < -2 ? "has declined since the last visit" : "is stable")}.");
        s.AppendLine();
        s.AppendLine($"On examination: weight {clinicWeight:0.0} kg, blood pressure {sys:0}/{dia:0} mmHg.");
        if (lab != null)
        {
            s.AppendLine();
            s.Append($"Results ({lab.Date:dd/MM/yyyy}): creatinine {lab.Creatinine:0} umol/l");
            if (lab.Egfr.HasValue) s.Append($", eGFR {lab.Egfr:0} ml/min/1.73m2");
            s.AppendLine($", urea {lab.Urea:0.0}, potassium {lab.Potassium:0.0} mmol/l, haemoglobin {lab.Hb:0} g/l, " +
                $"phosphate {lab.Phosphate:0.00} mmol/l, adjusted calcium {lab.Calcium:0.00} mmol/l, albumin {lab.Albumin:0} g/l.");
        }
        var current = DrugsOn(seen).ToList();
        if (current.Count > 0)
        {
            s.AppendLine();
            s.AppendLine("Current medication:");
            foreach (var d in current) s.AppendLine($"  {d.Drug} {d.Dose} {d.Frequency} ({d.Route})");
        }
        s.AppendLine();
        string plan = rx != null ? "No change to the dialysis prescription. Continue monthly bloods on dialysis."
            : lab?.Potassium > 5.8 ? "Potassium is high: dietetic advice given and the ramipril dose reviewed."
            : sys > 150 ? "Blood pressure is above target: please increase amlodipine to 10mg daily."
            : "Continue current treatment.";
        s.AppendLine($"Plan: {plan} We will see {pronoun} again in {(rx != null ? 6 : 3)} months.");
        s.AppendLine();
        s.AppendLine("Yours sincerely,");
        s.AppendLine();
        s.AppendLine(consultant.Name);
        s.AppendLine("Consultant Nephrologist");
        s.AppendLine();
        s.AppendLine("(Fictional demonstration data)");
        return s.ToString();
    }

    // ---------------------------------------------------------------- diagnoses, allergies, identity

    private void DiagnosisList()
    {
        p.Add(T.Diagnoses).Set(A.DxDate, firstContact.AddDays(-r.Next(0, 400)))
            .Set(A.DxCode, m.LookupByCode(A.DxCode, disease.ReadCode)).Set(A.DxComment, disease.Comment);
        foreach (var c in comorbidities)
        {
            DateOnly date = c == FakeData.Hyperparathyroidism && hdStart.HasValue
                ? Min(end, hdStart.Value.AddMonths(r.Next(6, 30)))
                : Max(dob.AddYears(25), firstContact.AddYears(-r.Next(0, 10)).AddDays(-r.Next(0, 365)));
            p.Add(T.Diagnoses).Set(A.DxDate, date).Set(A.DxCode, m.LookupByCode(A.DxCode, c.ReadCode)).Set(A.DxComment, c.Comment);
        }
        p.Add(T.Diagnoses).Set(A.DxDate, firstContact)
            .Set(A.DxCode, m.LookupByCode(A.DxCode, "K05..")).Set(A.DxComment, $"CKD stage {(egfrStart < 15 ? 5 : egfrStart < 30 ? 4 : "3b")}");
        if (hdStart.HasValue)
            p.Add(T.Diagnoses).Set(A.DxDate, hdStart.Value)
                .Set(A.DxCode, m.LookupByCode(A.DxCode, "K05..")).Set(A.DxComment, "Started haemodialysis");
    }

    private void Allergies()
    {
        if (!Chance(0.25)) return;
        foreach (var a in FakeData.Allergies.OrderBy(_ => r.Next()).Take(Chance(0.3) ? 2 : 1))
        {
            p.Add(T.Allergies)
                .Set(A.AlDate, Between(firstContact, end)).Set(A.AlDrug, a.Drug).Set(A.AlAgent, a.Agent)
                .Set(A.AlReaction, a.Reaction).Set(A.AlSeverity, m.Lookup(A.AlSeverity, a.Severity));
        }
    }

    private void Identity()
    {
        string town = Pick(FakeData.Towns);
        string postcode = $"ZZ99 {r.Next(1, 10)}{(char)('A' + r.Next(0, 26))}{(char)('A' + r.Next(0, 26))}";
        string otherConditions = string.Join("; ", comorbidities.Select(c => c.Short));
        if (otherConditions.Length > 40) otherConditions = otherConditions[..40];

        p.Static
            .Set(A.Surname, p.Surname).Set(A.Forenames, p.Forenames).Set(A.HospitalNo, p.HospitalNo).Set(A.NhsNo, p.NhsNo)
            .Set(A.Address1, $"{r.Next(1, 200)} {Pick(FakeData.Streets)}").Set(A.Address2, town).Set(A.Address3, FakeData.County)
            .Set(A.Postcode, postcode)
            .Set(A.Phone1, $"01632 960{r.Next(0, 1000):D3}").Set(A.Phone2, Chance(0.3) ? $"01632 960{r.Next(0, 1000):D3}" : null)
            .Set(A.Mobile, Chance(0.7) ? $"07700 900{r.Next(0, 1000):D3}" : null)
            .Set(A.Sex, male ? "M" : "F").Set(A.Marital, Pick(new[] { "M", "M", "M", "S", "W", "D" }))
            .Set(A.Dob, dob).Set(A.Status, hdStart.HasValue ? "HD" : "CK")
            .Set(A.Height, Math.Round(height)).Set(A.Consultant, consultant.Code)
            .Set(A.FirstContact, firstContact).Set(A.FirstDialysis, hdStart)
            .Set(A.Diagnosis1, disease.Text).Set(A.Diagnosis2, otherConditions)
            .Set(A.Diagnosis3, hdStart.HasValue ? $"Haemodialysis since {hdStart:MM/yyyy}" : "Kidney clinic follow-up")
            .Set(A.EdtaCode, disease.Edta).Set(A.BloodGroup, PickWeighted(FakeData.BloodGroups));
    }

    // ---------------------------------------------------------------- helpers

    private bool Chance(double p) => r.NextDouble() < p;
    private double Uniform(double a, double b) => a + r.NextDouble() * (b - a);
    private T Pick<T>(IReadOnlyList<T> items) => items[r.Next(items.Count)];

    private double Normal(double mean, double sd)
    {
        double u1 = 1 - r.NextDouble(), u2 = r.NextDouble();
        return mean + sd * Math.Sqrt(-2 * Math.Log(u1)) * Math.Cos(2 * Math.PI * u2);
    }

    private int Poisson(double mean)
    {
        double l = Math.Exp(-mean), prod = r.NextDouble();
        int k = 0;
        while (prod > l) { k++; prod *= r.NextDouble(); }
        return k;
    }

    private string PickWeighted((string Text, double Weight)[] items)
    {
        double x = r.NextDouble() * items.Sum(i => i.Weight);
        foreach (var (text, w) in items) if ((x -= w) <= 0) return text;
        return items[^1].Text;
    }

    private DateOnly Between(DateOnly a, DateOnly b) => b <= a ? a : a.AddDays(r.Next(0, b.DayNumber - a.DayNumber + 1));
    private static DateOnly Max(DateOnly a, DateOnly b) => a > b ? a : b;
    private static DateOnly Min(DateOnly a, DateOnly b) => a < b ? a : b;
    private static double Years(DateOnly a, DateOnly b) => Math.Max(0.01, (b.DayNumber - a.DayNumber) / 365.25);

    // "Lt Wrist Fistula" → "left wrist fistula"
    private static string AccessText(string access) =>
        access.Replace("Lt ", "left ").Replace("Rt ", "right ").ToLowerInvariant();

    private static string[] Wrap(string text, int width)
    {
        var lines = new List<string>();
        var line = new StringBuilder();
        foreach (string word in text.Split(' '))
        {
            if (line.Length > 0 && line.Length + 1 + word.Length > width) { lines.Add(line.ToString()); line.Clear(); }
            if (line.Length > 0) line.Append(' ');
            line.Append(word);
        }
        if (line.Length > 0) lines.Add(line.ToString());
        return [.. lines];
    }
}
