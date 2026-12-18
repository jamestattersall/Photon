namespace DemoBuilder;

/// <summary>A view copied from the source database, less some attributes and captions (by Seq).</summary>
public sealed record CopiedView(
    short Id,
    string? Name = null,
    short? NRows = null,
    short[]? DropAttributes = null,
    short[]? DropCaptions = null,
    Dictionary<short, string>? RenameCaptions = null);

/// <summary>A view laid out here (attribute Ids are the source's, or new ones from <see cref="Screens.NewAttributes"/>).</summary>
public sealed record CustomView(
    short Id, string Name, short TableId, short NRows,
    (short AttributeId, byte X, byte Y)[] Attributes,
    (string Text, byte X, byte Y)[] Captions);

public sealed record NewAttribute(short Id, short DataTypeId, short TableId, string Name, string Comment,
    short DisplayLength, string? Format = null, short? LookupTypeId = null);

public sealed record MenuSpec(short Id, string Name, MenuItemSpec[] Items);

/// <summary>Function "SCRN" shows view Parameter1; "" with NextMenuId goes to that menu (-2: back); "2"/"3" page up/down.</summary>
public sealed record MenuItemSpec(byte Seq, string Name, string Function, short Parameter1 = 0, short NextMenuId = 0, short StartMenuId = 0);

/// <summary>
/// The demo's screens, menus and login. Attribute and view Ids are those of the source Proton
/// database, so the demo's layouts stay recognisable; new ones are numbered from 900 / 9001.
/// </summary>
public static class Screens
{
    public const short PatientEntityType = 1;
    public const short IdLineView = 128;

    /// <summary>Name, hospital number, NHS number.</summary>
    public static readonly short[] IndexTypes = [1, 2, 31];

    public static readonly CopiedView[] Copied =
    [
        new(IdLineView, DropAttributes: [2]),                          // ID line, less the DB number
        new(551),                                                      // ALLERGIES
        new(513, Name: "U&E / LFT", DropCaptions: [1, 2]),             // less the note on a 2011 assay change
        new(515),                                                      // FBC
        new(517, DropAttributes: [4233], DropCaptions: [8]),           // VITAL SIGNS, less the dialysis timeline
        new(556),                                                      // CLINIC ATTENDANCE
        new(232, Name: "CLINIC LETTERS", RenameCaptions: new() { [0] = "CLINIC LETTERS" }),
        new(600),                                                      // HAEMODIALYSIS TREATMENT PRESCRIPTION
        new(536),                                                      // DIALYSIS SCHEDULE
        new(500, NRows: 15),                                           // HAEMODIALYSIS RECORD (one row per page in Proton)
        new(599),                                                      // DIALYSIS FLOW SHEET
        new(558),                                                      // DRUG PRESCRIPTION RECORD
        new(803),                                                      // ADMISSION RECORD
        new(801),                                                      // DISCHARGE SUMMARY
        new(802),                                                      // ALL DISCHARGE SUMMARIES
    ];

    public static readonly CustomView[] Custom =
    [
        // the source's IDENTITY less its other hospitals' numbers, extra phones and local codes
        new(1, "IDENTITY", -1, 1,
            [
                (5, 18, 4), (6, 39, 4),
                (10, 18, 6), (11, 18, 7), (12, 18, 8), (13, 18, 9),
                (14, 18, 11), (15, 18, 12), (992, 18, 13), (18, 18, 15),
                (3, 64, 6), (991, 64, 7), (7, 64, 8), (8, 64, 9), (9, 64, 11), (1, 64, 12), (989, 64, 13),
                (16, 64, 15), (17, 64, 16),
            ],
            [
                ("IDENTITY", 35, 3), ("Name", 1, 4), ("Address", 1, 6), ("Postcode", 1, 9),
                ("Telephone", 1, 11), ("Telephone 2", 1, 12), ("Mobile", 1, 13), ("Consultant", 1, 15),
                ("Hospital No.", 45, 6), ("NHS Number", 45, 7), ("Gender", 45, 8), ("Marital status", 45, 9),
                ("Date of birth", 45, 11), ("Status", 45, 12), ("Height (cm)", 45, 13),
                ("First contact", 45, 15), ("First dialysis", 45, 16),
            ]),

        // the source's CLINICAL ID less tissue typing and local flags
        new(3, "CLINICAL IDENTITY", -1, 1,
            [(29, 19, 5), (31, 19, 6), (33, 19, 7), (35, 19, 9), (36, 43, 9), (7, 66, 9)],
            [("CLINICAL IDENTITY", 31, 3), ("Diagnosis", 1, 5), ("EDTA code", 1, 9), ("Blood group", 30, 9), ("Gender", 58, 9)]),

        // new: the source has no list of diagnoses
        new(900, "DIAGNOSES", 900, 16,
            [(9001, 1, 5), (9002, 13, 5), (9003, 55, 5)],
            [("DIAGNOSES", 35, 3), ("Date", 1, 4), ("Diagnosis", 13, 4), ("Comment", 55, 4)]),
    ];

    public static readonly NewAttribute[] NewAttributes =
    [
        new(9001, 4, 900, "DX.DATE", "Date diagnosed", 10, "dd.MM.yyyy"),
        new(9002, 3, 900, "DX.CODE", "Diagnosis (Read code)", 40, LookupTypeId: 12),
        new(9003, 1, 900, "DX.COM", "Diagnosis comment", 25),
    ];

    /// <summary>Tables added when the source lacks them (500's view exists in Proton but its table was never imported).</summary>
    public static readonly (short Id, string Name, short DateAttributeId)[] NewTables =
    [
        (500, "Haemodialysis record", 3073),
        (900, "Diagnoses", 9001),
    ];

    public static readonly Dictionary<short, string> TableNames = new()
    {
        [599] = "Dialysis flow sheet",   // was named after the one unit that used it
    };

    /// <summary>Changes to copied attributes. Every attribute's Quark (calculation) is cleared: the demo has no procedures.</summary>
    public static readonly Dictionary<short, (short? DisplayLength, float? Min, float? Max, string? Comment)> AttributeChanges = new()
    {
        [991] = (12, null, null, "NHS number"),
        [3076] = (null, -704, -661, null),       // HD.DIAL had no range: the dialysers' dictionary entries
        [3078] = (null, -2535, -2532, null),     // HD.TYP: HD, HF, HDF, PE (was 216 entries)
        [5041] = (null, null, null, "Date of dialysis session"),
    };

    public const short TabularMenu = 9;

    public static readonly MenuSpec[] Menus =
    [
        new(1, "PHOTON DEMO",
        [
            new(0, "Identity", "SCRN", 1),
            new(1, "Clinical ID", "SCRN", 3),
            new(2, "Diagnoses", "SCRN", 900),
            new(3, "Allergies", "SCRN", 551),
            new(4, "Results", "", NextMenuId: 2),
            new(5, "Clinic", "", NextMenuId: 3),
            new(6, "Admissions", "", NextMenuId: 4),
            new(7, "Dialysis", "", NextMenuId: 5),
            new(8, "Drugs", "SCRN", 558),
        ]),
        new(2, "Results", [new(0, "U&E / LFT", "SCRN", 513), new(1, "FBC", "SCRN", 515), new(8, "Prev menu", "", NextMenuId: -2)]),
        new(3, "Clinic", [new(0, "Attendance", "SCRN", 556), new(1, "Vital signs", "SCRN", 517), new(2, "Letters", "SCRN", 232), new(8, "Prev menu", "", NextMenuId: -2)]),
        new(4, "Admissions", [new(0, "Admission", "SCRN", 803), new(1, "Discharge", "SCRN", 801), new(2, "All disch.", "SCRN", 802), new(8, "Prev menu", "", NextMenuId: -2)]),
        new(5, "Dialysis", [new(0, "HD prescrip", "SCRN", 600), new(1, "Schedule", "SCRN", 536), new(2, "HD record", "SCRN", 500), new(3, "Flow sheet", "SCRN", 599), new(8, "Prev menu", "", NextMenuId: -2)]),
        // shown after a screen with rows to page through, as Proton's *Tabular retrieval menu
        new(TabularMenu, "*Tabular retrieval", [new(0, "Change", "5"), new(6, "Down screen", "3"), new(7, "Up screen", "2"), new(8, "Finished", "6", NextMenuId: -2)]),
    ];
}
