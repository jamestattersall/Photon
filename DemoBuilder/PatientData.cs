namespace DemoBuilder;

/// <summary>A coded value: a Lookups.Id.</summary>
public readonly record struct LookupValue(int Id);

/// <summary>A long text value (ValueLongTexts), such as a letter.</summary>
public sealed record LongText(string Text);

/// <summary>One row of a table: attribute Id → value (string, number, DateOnly, TimeOnly, LookupValue or LongText).</summary>
public sealed class Row : Dictionary<short, object>
{
    public Row Set(short attributeId, object? value)
    {
        if (value is not null and not "") this[attributeId] = value;
        return this;
    }
}

/// <summary>One generated patient: identifiers, the static row and the rows of each table (any order).</summary>
public sealed class PatientData
{
    public required int Id { get; init; }
    public required string Surname { get; init; }
    public required string Forenames { get; init; }
    public required string HospitalNo { get; init; }
    public required string NhsNo { get; init; }
    public Row Static { get; } = [];
    public Dictionary<short, List<Row>> Tables { get; } = [];

    public Row Add(short tableId)
    {
        if (!Tables.TryGetValue(tableId, out var rows)) Tables[tableId] = rows = [];
        var row = new Row();
        rows.Add(row);
        return row;
    }
}

/// <summary>Source table Ids used by the generator.</summary>
public static class T
{
    public const short Diagnoses = 900, Allergies = 551, UE = 513, FBC = 515, Vitals = 517, Clinic = 556, Letters = 232,
        HdRecord = 500, FlowSheet = 599, HdPrescription = 600, Schedule = 536, Drugs = 558, Admissions = 800;
}

/// <summary>Source attribute Ids used by the generator (see Screens for the views they are on).</summary>
public static class A
{
    // identity (static)
    public const short Status = 1, HospitalNo = 3, Surname = 5, Forenames = 6, Sex = 7, Marital = 8, Dob = 9,
        Address1 = 10, Address2 = 11, Address3 = 12, Postcode = 13, Phone1 = 14, Phone2 = 15, FirstContact = 16,
        FirstDialysis = 17, Consultant = 18, Height = 989, NhsNo = 991, Mobile = 992;
    // clinical identity (static)
    public const short Diagnosis1 = 29, Diagnosis2 = 31, Diagnosis3 = 33, EdtaCode = 35, BloodGroup = 36;
    // diagnoses (new table 900)
    public const short DxDate = 9001, DxCode = 9002, DxComment = 9003;
    // allergies
    public const short AlDate = 4513, AlDrug = 4514, AlAgent = 4515, AlReaction = 4516, AlSeverity = 4517;
    // U&E / LFT
    public const short UeDate = 4136, UeTime = 4137, Na = 4138, K = 4139, Cl = 4140, Hco3 = 4141, Urea = 4142, Creat = 4143,
        Bili = 4148, Alt = 4150, Alp = 4149, TotalProtein = 4144, Albumin = 4145, Calcium = 4146, UnadjCalcium = 4126, Phosphate = 4147;
    // FBC
    public const short FbcDate = 4159, FbcTime = 4160, Hb = 4162, Wbc = 4161, Platelets = 4164, Mcv = 4163, Hct = 4236, Rbc = 4237,
        RetPct = 4165, RetAbs = 4125, Hypochromic = 4131, Neut = 4166, Lymph = 4169, Mono = 4170, Eos = 4167, Baso = 4168;
    // vital signs
    public const short VsDate = 4178, VsTime = 4179, Weight = 4180, Systolic = 4181, Diastolic = 4182, IdealWeight = 4183;
    // clinic attendance
    public const short ClDate = 4641, ClAppt = 4642, ClApptTime = 4643, ClArrived = 4644, ClSeen = 4645, ClSeenBy = 4646,
        ClDeparted = 4647, ClComment = 4648;
    // letters
    public const short LtDate = 1543, LtTime = 1544, LtType = 1545, LtName = 1546, LtText = 1547;
    // haemodialysis record
    public const short HdDate = 3073, HdMachine = 3074, HdVolume = 3075, HdDialyser = 3076, HdDiffTime = 3077, HdType = 3078,
        HdLocation = 3079, HdStart = 3080, HdEnd = 3081, HdFiltered = 3082;
    // dialysis flow sheet
    public const short FsDate = 5041, FsTime = 5042, FsLyingSys = 5043, FsLyingDia = 5044, FsStandSys = 5045, FsStandDia = 5046,
        FsWeight = 5047, FsGain = 5048, FsLitres = 5049, FsMachine = 5050, FsBm = 5051;
    // haemodialysis prescription
    public const short RxDate = 5000, RxMins = 5001, RxDryWeight = 5002, RxBloodFlow = 5003, RxBm = 5054, RxNeedle = 5056,
        RxNeedleArt = 5005, RxNeedleVen = 5006, RxLock1 = 5035, RxLock2 = 5036, RxLockSolution = 5107, RxCleaning = 5144,
        RxShift1 = 5008, RxShift2 = 5009, RxShift3 = 5010, RxCuff = 5055, RxNote = 5020, RxDialyser = 5011, RxTherapy = 5038,
        RxDialysate = 5012, RxSodium = 4998, RxBicarbonate = 5105, RxTemperature = 5039, RxDialysateFlow = 5013,
        RxAnticoagulant = 5106, RxHeparinLoad = 5014, RxHeparinHourly = 5015, RxPerWeek = 5024, RxStopTime = 5040,
        RxAccess1 = 5145, RxAccess2 = 5146;
    // dialysis schedule: Monday..Sunday on/off and times on
    public const short SchDate = 4376, SchMins = 4393, SchDialyser = 4394, SchBloodFlow = 4395, SchDialysateFlow = 4396, SchTargetDay = 4397;
    public static readonly short[] SchDays = [4377, 4378, 4379, 4380, 4381, 4382, 4383];
    public static readonly short[] SchTimes = [4386, 4387, 4388, 4389, 4390, 4391, 4392];
    // drug prescriptions
    public const short DrStart = 4673, DrStop = 4674, DrDrug = 4675, DrDose = 4676, DrFrequency = 4677, DrRoute = 4678,
        DrDoctor = 4679, DrStoppedBy = 4681;
    // admissions and discharge summaries (table 800)
    public const short AdDate = 8049, AdDischarged = 8050, AdHospital = 8060, AdWard = 8053, AdReason1 = 8051, AdReason2 = 8052,
        AdFinal1 = 8062, AdFinal2 = 8063, AdFinal3 = 8064, AdSummary = 8054, AdPlan1 = 8075, AdPlan2 = 8076, AdPlan3 = 8077,
        AdOutcome = 8061, AdClinicType = 8058, AdClinicLocation = 8074, AdFollowUpIn = 8056, AdFollowUpUnit = 8057,
        AdDoctor = 8059, AdCurrentWard = 8090, AdBed = 8093, AdHistory1 = 8091, AdHistory2 = 8092;
}
