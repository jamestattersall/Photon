namespace DemoBuilder;

public sealed record Clinician(string Code, string Name);

/// <summary>A primary renal disease: clinical ID text, EDTA code, Read code for the diagnosis list.</summary>
public sealed record PrimaryDisease(string Text, string Edta, string ReadCode, string Comment, double Weight, bool Diabetic = false);

public sealed record Comorbidity(string Short, string ReadCode, string Comment);

public sealed record Allergy(string Drug, string Agent, string Reaction, string Severity);

/// <summary>An admission: reasons, diagnosis, management plan and the history that goes in the summary.</summary>
public sealed record AdmissionReason(string Reason, string Detail, string Diagnosis, string Plan, string History);

/// <summary>
/// Fictional people, places and clinical content. Names are common British names combined at
/// random; places are invented; phone numbers are from Ofcom's ranges reserved for drama
/// (01632 960xxx, 07700 900xxx); postcodes use the ZZ99 pseudo-postcode area; NHS numbers start 999.
/// </summary>
public static class FakeData
{
    public static readonly string[] Surnames =
    [
        "SMITH", "JONES", "TAYLOR", "BROWN", "WILLIAMS", "WILSON", "JOHNSON", "DAVIES", "ROBINSON", "WRIGHT",
        "THOMPSON", "EVANS", "WALKER", "WHITE", "ROBERTS", "GREEN", "HALL", "WOOD", "JACKSON", "CLARKE",
        "PATEL", "KHAN", "HUSSAIN", "ALI", "BEGUM", "SHAH", "HUGHES", "EDWARDS", "TURNER", "HILL",
        "MOORE", "COOPER", "WARD", "MORRIS", "KING", "HARRISON", "BAKER", "LEE", "MARTIN", "ALLEN",
        "PARKER", "MORGAN", "BELL", "YOUNG", "MITCHELL", "KELLY", "CARTER", "SHAW", "LLOYD", "BARKER",
        "ATKINSON", "HOLMES", "CHAPMAN", "MARSHALL", "FLETCHER", "WALSH", "KAUR", "SINGH", "NOWAK", "OKONKWO",
    ];

    public static readonly string[] MaleForenames =
    [
        "John", "David", "Michael", "Peter", "Paul", "Robert", "James", "Stephen", "Mark", "Andrew",
        "Richard", "Christopher", "Brian", "Kevin", "Anthony", "Gary", "Ian", "Mohammed", "Imran", "Tariq",
        "Rajesh", "Daniel", "Thomas", "George", "Keith", "Derek", "Colin", "Graham", "Neil", "Simon",
    ];

    public static readonly string[] FemaleForenames =
    [
        "Margaret", "Susan", "Patricia", "Linda", "Elizabeth", "Jean", "Christine", "Julie", "Karen", "Sarah",
        "Helen", "Janet", "Mary", "Ann", "Joan", "Sandra", "Gillian", "Rachel", "Emma", "Nicola",
        "Fatima", "Shazia", "Nasreen", "Priya", "Amanda", "Deborah", "Pauline", "Brenda", "Carol", "Lesley",
    ];

    public static readonly string[] Streets =
    [
        "Mill Lane", "Church Street", "Station Road", "Park Avenue", "Victoria Road", "Elm Grove", "Oak Crescent",
        "Moor View", "Westfield Road", "Beech Close", "Chapel Street", "Highfield Terrace", "Meadow Way",
        "Kings Road", "Queens Drive", "Orchard Rise", "Willow Court", "Ash Grove", "Holly Bank", "Springfield Mount",
    ];

    public static readonly string[] Towns =
        ["Northgate", "Southfield", "Eastbrook", "Westvale", "Riverside", "Hillcrest", "Lakeside", "Fairmoor", "Ashby Green", "Thornley"];

    public const string County = "Northshire";

    public static readonly Clinician[] Consultants =
    [
        new("JKM", "Dr J K Mercer"), new("AHB", "Dr A H Bryce"), new("SLP", "Dr S L Pennington"),
        new("RTO", "Dr R T Okafor"), new("CEW", "Dr C E Whitlock"), new("NDF", "Dr N D Fairbairn"),
    ];

    public static readonly string[] JuniorDoctors =
        ["Dr L Ashworth", "Dr P Sandhu", "Dr K Nwosu", "Dr E Lindqvist", "Dr M Rahman", "Dr T Gallagher", "Dr H Osei"];

    public static readonly string[] GeneralPractitioners =
        ["Dr A Kershaw", "Dr B Iqbal", "Dr C Henshall", "Dr D Mensah", "Dr E Fairclough", "Dr F Thornton", "Dr G Dhillon"];

    public static readonly string[] Practices =
        ["Northgate Medical Practice", "Southfield Health Centre", "Eastbrook Surgery", "Riverside Family Practice", "Hillcrest Medical Centre"];

    /// <summary>Haemodialysis units (sanitized "location of care" codes) and their hospital.</summary>
    public static readonly string[] DialysisUnits = ["NGH4", "NGH55", "NGH58", "SGH", "EBP", "RIV"];

    public static readonly PrimaryDisease[] PrimaryDiseases =
    [
        new("Diabetic nephropathy (type 2 diabetes)", "81", "C104.", "Long-standing type 2 diabetes", 0.28, Diabetic: true),
        new("Hypertensive nephrosclerosis", "72", "K05..", "Presumed hypertensive", 0.14),
        new("IgA nephropathy", "12", "K0326", "Biopsy proven", 0.10),
        new("Chronic glomerulonephritis", "10", "K02..", "Not biopsied", 0.08),
        new("Adult polycystic kidney disease", "41", "PD11.", "Ultrasound diagnosis, family history", 0.10),
        new("Membranous nephropathy", "14", "K031.", "Biopsy proven", 0.04),
        new("Lupus nephritis", "84", "N000.", "Renal biopsy class IV", 0.03),
        new("Granulomatosis with polyangiitis (ANCA)", "74", "G754.", "PR3 ANCA positive", 0.03),
        new("Chronic kidney disease, cause uncertain", "00", "K05..", "Small kidneys on ultrasound", 0.20),
    ];

    public static readonly Comorbidity Hypertension = new("Hypertension", "G20..", "");
    public static readonly Comorbidity Diabetes = new("Type 2 diabetes", "C10..", "Diet and tablets");
    public static readonly Comorbidity Ihd = new("IHD", "G3...", "Angina");
    public static readonly Comorbidity Stroke = new("Stroke", "G66..", "No residual weakness");
    public static readonly Comorbidity Gout = new("Gout", "C34..", "");
    public static readonly Comorbidity Hyperparathyroidism = new("Secondary HPT", "K08y1", "Renal bone disease");

    public static readonly (string Text, double Weight)[] BloodGroups =
        [("O POS", 0.37), ("A POS", 0.35), ("B POS", 0.08), ("AB POS", 0.03), ("O NEG", 0.07), ("A NEG", 0.07), ("B NEG", 0.02), ("AB NEG", 0.01)];

    public static readonly Allergy[] Allergies =
    [
        new("Penicillin", "", "Rash", "Moderate"), new("Penicillin", "", "Anaphylaxis", "Severe"),
        new("Codeine", "", "Vomiting", "Mild"), new("Trimethoprim", "", "Rash", "Mild"),
        new("Clarithromycin", "", "Diarrhoea", "Mild"), new("Ibuprofen", "", "Bronchospasm", "Severe"),
        new("Morphine", "", "Confusion", "Moderate"), new("", "Latex", "Urticaria", "Moderate"),
        new("", "Elastoplast", "Irritation", "Mild"), new("", "Chlorhexidine", "Rash", "Moderate"),
    ];

    public static readonly AdmissionReason[] HdAdmissions =
    [
        new("Fluid overload", "Breathless after missed dialysis", "Fluid overload", "Reduce target weight by 1 kg",
            "Missed two sessions. Orthopnoea and peripheral oedema. Required extra ultrafiltration."),
        new("Hyperkalaemia", "Potassium 7.1 mmol/l on routine bloods", "Hyperkalaemia", "Dietetic review of potassium intake",
            "Weakness. ECG showed peaked T waves. Treated with calcium gluconate and insulin/dextrose, then dialysed."),
        new("Fever on dialysis", "Rigors during dialysis", "Tunnelled line infection (S. aureus)", "Two weeks IV antibiotics on dialysis",
            "Rigors 30 minutes into dialysis. Blood cultures grew S. aureus. Line exit site clean."),
        new("Fistula not working", "Unable to needle AV fistula", "Thrombosed AV fistula", "Vascular access surveillance",
            "No thrill or bruit. Fistulogram and thrombectomy by the vascular team; fistula used again the next day."),
        new("Pneumonia", "Productive cough and fever", "Community acquired pneumonia", "Complete oral antibiotics",
            "Right basal consolidation on chest X-ray. CRP 180. Improved on IV then oral antibiotics."),
        new("Chest pain", "Central chest pain on dialysis", "Non-ST elevation myocardial infarction", "Cardiology clinic follow-up",
            "Troponin rise. Medically managed; angiography deferred. Started on dual antiplatelet therapy."),
        new("Fall", "Fall at home, unable to get up", "Mechanical fall, no fracture", "Physiotherapy and OT at home",
            "No head injury. X-rays showed no fracture. Postural drop after dialysis; target weight reviewed."),
    ];

    public static readonly AdmissionReason[] CkdAdmissions =
    [
        new("Acute kidney injury", "Diarrhoea and vomiting for 3 days", "AKI on CKD (dehydration)", "Restart ramipril when kidney function stable",
            "Creatinine rose to twice baseline. Ramipril and diuretics held; IV fluids. Kidney function recovered to baseline."),
        new("Breathlessness", "Breathless with ankle swelling", "Fluid overload", "Increase furosemide; daily weights",
            "Bilateral pleural effusions. Responded to IV furosemide; 4 kg diuresis."),
        new("Pneumonia", "Cough and fever", "Community acquired pneumonia", "Complete oral antibiotics",
            "Left lower lobe consolidation. Treated with antibiotics; kidney function stable."),
        new("Painful knee", "Hot swollen right knee", "Acute gout", "Prednisolone course; review allopurinol",
            "Aspirate showed urate crystals. NSAIDs avoided; treated with a short course of prednisolone."),
    ];

    public static readonly string[] ClinicComments =
        ["", "", "", "Routine review", "Seen with daughter", "Bloods taken", "Transport late", "Seen with husband", "Seen with wife", "Interpreter booked"];
}
