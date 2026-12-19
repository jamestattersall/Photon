// Photon single-file demo: answers the page's API requests from data embedded in the page,
// in place of Photon's server (Program.cs / ProtonRepository.cs / ValueEditor.cs / AdminRepository.cs).
// Built into the page by DemoBuilder (Output=Html, HtmlWriter.cs). Each endpoint returns what the
// server would; the comments name the server code it mirrors, so the two can be kept in step.
//
// The metadata is held as the database's rows (d.tables.Views, ...): the screens, menus and ID line are
// worked out from them as ProtonRepository's SQL does, so the admin page (which changes the rows) shows
// on the screens. Changes to values or metadata last until the page is reloaded.
(() => {
    'use strict'

    const unpack = async id => {
        const base64 = document.getElementById(id).textContent.trim()
        const bytes = Uint8Array.fromBase64 ? Uint8Array.fromBase64(base64)
            : Uint8Array.from(atob(base64), c => c.charCodeAt(0))
        return new Response(new Blob([bytes]).stream().pipeThrough(new DecompressionStream('gzip')))
    }

    // the data: gzipped JSON, base64, in <script id="photon-demo-data"> (HtmlWriter.cs)
    const ready = (async () => await (await unpack('photon-demo-data')).json())()

    const clone = x => JSON.parse(JSON.stringify(x))
    const compare = (a, b) => (a ?? '').localeCompare(b ?? '', 'en', { sensitivity: 'base' })   // as SQL's case-insensitive collation
    const contains = (text, part) => (text ?? '').toLowerCase().includes(part.toLowerCase())     // LIKE '%part%'
    const startsWith = (text, part) => (text ?? '').toLowerCase().startsWith(part.toLowerCase()) // LIKE 'part%'

    // ------------------------------------------------------------------ metadata, from the tables' rows

    // what ProtonRepository reads from the metadata tables, worked out once and again after an admin change
    const metadata = d => d.metadata ??= buildMetadata(d)

    function buildMetadata(d) {
        const T = d.tables
        const byId = rows => new Map(rows.map(r => [r.Id, r]))
        const attributes = byId(T.Attributes), tables = byId(T.Tables)
        const dataTypes = byId(T.DataTypes), lookupTypes = byId(T.LookupTypes)
        const groupBy = (rows, column) => {
            const m = new Map()
            for (const r of rows) { if (!m.has(r[column])) m.set(r[column], []); m.get(r[column]).push(r) }
            return m
        }
        const viewAttributes = groupBy(T.ViewAttributes, 'ViewId'), captions = groupBy(T.ViewCaptions, 'ViewId')

        // ProtonRepository.GetViews / GetViewAttributes / GetViewCaptions
        const view = v => {
            const table = tables.get(v.TableId)
            return {
                id: v.Id, name: v.Name, nRows: v.NRows, dateAttributeId: table?.DateAttributeId ?? 0, tableId: v.TableId,
                captions: (captions.get(v.Id) ?? []).map(c => ({ text: c.Caption ?? '', x: c.X, y: c.Y })),
                viewAttributes: (viewAttributes.get(v.Id) ?? []).flatMap(va => {
                    const a = attributes.get(va.AttributeId)
                    if (!a) return []   // INNER JOIN Attributes
                    return [{
                        attributeId: va.AttributeId, name: a.Name + (a.Comment == null ? '' : ' ' + a.Comment),
                        x: va.X, y: va.Y, dataTypeId: a.DataTypeId, displayLength: a.DisplayLength,
                        tableId: a.TableId, calculated: (a.Quark ?? 0) !== 0,
                    }]
                }),
            }
        }
        // ProtonRepository.GetEntityTypes: index types and the views (with a name) of the entity type's tables, by name
        const entityTypes = T.EntityTypes.map(et => ({
            id: et.Id, name: et.Name, defaultIndexTypeId: et.DefaultIndexTypeId, idlineViewId: et.IdLineViewId,
            indexTypes: T.IndexTypes.filter(t => t.EntityTypeId === et.Id).map(t => ({ id: t.Id, name: t.Name })),
            views: T.Views.filter(v => (v.Name ?? '') !== '' && tables.get(v.TableId)?.EntityTypeId === et.Id)
                .sort((a, b) => compare(a.Name, b.Name)).map(view),
        }))
        const views = new Map(T.Views.map(v => [v.Id, view(v)]))

        // GetEntityIdLine: the attributes of the patients' entity type's ID line view
        const patientType = T.EntityTypes.find(et => et.Id === d.patientEntityTypeId)
        const idLine = (viewAttributes.get(patientType?.IdLineViewId) ?? [])
            .filter(va => attributes.has(va.AttributeId))
            .filter((va, i, all) => all.findIndex(x => x.AttributeId === va.AttributeId && x.X === va.X) === i)
            .sort((a, b) => a.X - b.X)
            .map(va => ({ attributeId: va.AttributeId, x: va.X, dataTypeId: attributes.get(va.AttributeId).DataTypeId, format: attributes.get(va.AttributeId).Format }))

        return {
            entityTypes, views, idLine, attributes, tables, dataTypes, lookupTypes,
            lookupNames: new Map(T.Lookups.map(l => [l.Id, l.Name])),
            // the attributes a view shows (GetViewValues)
            viewAttributeIds: id => [...new Set((viewAttributes.get(id) ?? []).map(va => va.AttributeId))],
        }
    }

    // a patient's values of one attribute: index i holds row (Seq) i + 1. Each is text as GetViewValues
    // returns it, or a lookup's Id (a number), shown as the lookup's name
    const values = (d, entityId, attributeId) => d.patients[entityId]?.v[attributeId] ?? []
    const shown = (d, value) => typeof value === 'number' ? metadata(d).lookupNames.get(value) ?? '' : value

    // the lookups an attribute may take: its lookup type, or for type -1 (Proton's dictionary) Ids Min..Max
    function candidates(d, attributeId) {
        const a = metadata(d).attributes.get(Number(attributeId))
        if (!a) return []
        if (a.LookupTypeId > 0) return d.tables.Lookups.filter(l => l.LookupTypeId === a.LookupTypeId)
        if (a.LookupTypeId === -1 && a.Min != null && a.Max != null) return d.tables.Lookups.filter(l => l.LookupTypeId === -1 && l.Id >= a.Min && l.Id <= a.Max)
        return []
    }
    const lookupItem = l => ({ id: l.Id, name: l.Name, code: l.Code ?? null })

    // ProtonRepository.GetAttributeConfig's columns (the demo runs no Quark)
    function attributeConfig(d, a) {
        const m = metadata(d)
        return {
            id: a.Id, name: a.Name, comment: a.Comment, dataType: m.dataTypes.get(a.DataTypeId)?.Name ?? null,
            lookupType: a.LookupTypeId != null ? m.lookupTypes.get(a.LookupTypeId)?.Name ?? null : null,
            lookupTypeId: a.LookupTypeId, max: a.Max, min: a.Min, quark: null, dateAttributeId: a.DateAttributeId,
        }
    }

    // ProtonRepository.GetMenu: items 0-8 with a name that do something
    function menu(d, id) {
        const m = d.tables.Menus.find(x => x.Id === Number(id))
        if (!m) return { id: Number(id), name: '', menuItems: [] }
        const functions = ['SCRN', 'CHGE', '1', '2', '3', '5', '6', 'RUNT', 'RUNQ']
        return {
            id: m.Id, name: m.Name,
            menuItems: d.tables.MenuItems
                .filter(i => i.MenuId === m.Id && i.Seq < 9 && (i.Name ?? '').trim() !== ''
                    && (functions.includes(i.Function) || i.NextMenuId !== 0 || i.StartMenuId !== 0))
                .sort((a, b) => a.Seq - b.Seq)
                .map(i => ({
                    seq: i.Seq, name: i.Name, priv1: i.Priv1, priv2: i.Priv2, function: i.Function, flags: i.Flags,
                    parameter1: i.Parameter1, parameter2: i.Parameter2, parameter3: i.Parameter3, parameter4: i.Parameter4,
                    nextMenuId: i.NextMenuId, startMenuId: i.StartMenuId, forEdit: (i.Flags & 32) === 32,
                })),
        }
    }

    // "dd.MM.yyyy" etc. applied to "yyyy-mm-dd" (GetEntityIdLine uses FORMAT(value, Attributes.Format))
    function formatDate(iso, format) {
        if (!format) return iso
        const [y, m, dd] = iso.split('-')
        return format.replace('yyyy', y).replace('yy', y.substring(2)).replace('MM', m).replace('dd', dd)
    }

    // ------------------------------------------------------------------ GET endpoints

    const routes = {
        // Program.cs GET /user: here, no Windows login
        user: d => ({ userName: 'demo', requireNetworkLogin: false, loginMessage: d.loginMessage }),

        // ProtonRepository.GetEntityTypes
        EntityTypes: d => clone(metadata(d).entityTypes),

        // ProtonRepository.GetMenu
        Menu: (d, [id]) => menu(d, id),

        // ProtonRepository.GetIndexes: a number finds that entity; otherwise terms starting with the search
        Indexes: (d, [typeId, page, nRows], search) => {
            const type = Number(typeId), s = (search ?? '').trim()
            const ofType = d.indexes.filter(i => i[0] === type)
            if (/^-?\d+$/.test(s)) return ofType.filter(i => i[2] === Number(s)).map(i => ({ term: i[1], entityId: i[2] }))
            const n = Number(nRows), start = Number(page) * n
            return ofType.filter(i => i[1].toUpperCase().startsWith(s.toUpperCase()))
                .sort((a, b) => compare(a[1], b[1]))
                .slice(start, start + n)
                .map(i => ({ term: i[1], entityId: i[2] }))
        },

        // GetEntityIdLine: row 1 of each ID line attribute, dates in the attribute's format
        IdValues: (d, [entityId]) => metadata(d).idLine.flatMap(a => {
            const value = values(d, entityId, a.attributeId)[0]
            if (value == null) return []
            const text = shown(d, value)
            return [{ text: a.dataTypeId === 4 ? formatDate(text, a.format) : text, x: a.x, y: 0, dataTypeId: 0, attributeId: 0 }]
        }),

        // GetViewValues: the view's attributes, rows page * NRows + 1 to page * NRows + NRows
        ViewValues: (d, [viewId, entityId, page]) => {
            const view = metadata(d).views.get(Number(viewId))
            if (!view) return []
            const first = Number(page) * view.nRows   // index of row page * NRows + 1
            const result = []
            for (const attributeId of metadata(d).viewAttributeIds(view.id)) {
                const vs = values(d, entityId, attributeId)
                for (let i = first; i < first + view.nRows && i < vs.length; i++)
                    if (vs[i] != null) result.push({ attributeId, seq: i + 1, text: shown(d, vs[i]) })
            }
            return result
        },

        // ProtonRepository.NPages: pages of the view's table (by its date attribute); 0 for one-row (static) views
        NPages: (d, [viewId, entityId]) => {
            const view = metadata(d).views.get(Number(viewId))
            if (!view?.dateAttributeId) return 0
            const rows = values(d, entityId, view.dateAttributeId).length
            return rows === 0 ? 0 : Math.ceil(rows / view.nRows)
        },

        // ProtonRepository.GetDatedValues: an attribute's numbers with their row's date, oldest first
        DatedValues: (d, [entityId, attributeId]) => {
            const m = metadata(d)
            const a = m.attributes.get(Number(attributeId))
            const dateAttributeId = m.tables.get(a?.TableId)?.DateAttributeId
            if (!dateAttributeId) return []
            const numbers = values(d, entityId, attributeId), dates = values(d, entityId, dateAttributeId)
            const result = []
            numbers.forEach((n, i) => {
                const value = typeof n === 'string' ? Number.parseFloat(n) : NaN   // not lookups
                if (dates[i] != null && !Number.isNaN(value)) result.push({ date: dates[i], value })
            })
            return result.sort((x, y) => x.date.localeCompare(y.date))
        },

        // ProtonRepository.GetLongText
        LongText: (d, [entityId, attributeId, seq]) =>
            ({ text: d.patients[entityId]?.t[attributeId]?.[seq] ?? 'String not found.' }),

        // ProtonRepository.GetLookups: by name, a page at a time
        Lookups: (d, [attributeId, page, nRows]) => {
            const n = Number(nRows), start = Number(page) * n
            return candidates(d, attributeId).sort((a, b) => compare(a.Name, b.Name))
                .slice(start, start + n).map(l => ({ id: l.Id, name: l.Name }))
        },

        // ProtonRepository.GetAttributeConfig: the attribute and its first 20 lookups
        AttributeConfig: (d, [attributeId]) => {
            const a = metadata(d).attributes.get(Number(attributeId))
            if (!a) return null
            return { ...attributeConfig(d, a), lookups: candidates(d, attributeId).slice(0, 20).map(l => ({ id: l.Id, name: l.Name })) }
        },

        // ProtonRepository.GetLookupInfo: for the lookup picker, all of them when few (Program.cs: 150)
        LookupInfo: (d, [attributeId]) => {
            const c = candidates(d, attributeId)
            return {
                count: c.length,
                maxLength: c.reduce((m, l) => Math.max(m, (l.Name ?? '').length), 0),
                items: c.length <= 150 ? [...c].sort((a, b) => compare(a.Name, b.Name)).map(lookupItem) : null,
            }
        },

        // ProtonRepository.SearchLookups: name containing the term or code starting with it; names starting with it first
        LookupSearch: (d, [attributeId, nRows], term) => {
            const t = (term ?? '').trim()
            return candidates(d, attributeId)
                .filter(l => contains(l.Name, t) || startsWith(l.Code, t))
                .sort((a, b) => (startsWith(b.Name, t) - startsWith(a.Name, t)) || compare(a.Name, b.Name))
                .slice(0, Number(nRows) || 200)
                .map(lookupItem)
        },

        // the AttributeUse procedure (worked out when the page was built)
        AttributeUse: (d, [attributeId]) => clone(d.attributeUse[attributeId] ?? { nEntities: 0, latest: '0001-01-01', perEntity: 1 }),
    }

    // ------------------------------------------------------------------ POST endpoints

    const postRoutes = {
        // Program.cs POST /login: only the Proton password; no Windows or network login. The demo user may
        // change values and metadata (the admin page)
        login: (d, body) => body?.pPwd === d.password
            ? { message: 'Login successful, loading...', isAuthenticated: true, isAdmin: true, canEdit: true, userStarter: { ...clone(d.userStarter), menu: menu(d, d.userStarter.menuId) } }
            : { message: 'Password does not match any in Proton.', isAuthenticated: false, isAdmin: false, canEdit: false, userStarter: null },
        SaveRow: (d, body) => editRow(d, body, false),
        DeleteRow: (d, body) => editRow(d, body, true),
        RunQuark: () => ({ ok: false, error: 'Quark procedures are not available in the demonstration', reports: [], warnings: [] }),
    }

    // ------------------------------------------------------------------ changing values (ValueEditor.cs)

    class EditError extends Error {
        constructor(message, conflict = false) { super(message); this.conflict = conflict }
    }
    const changedMessage = 'This row has been changed since it was shown (perhaps by someone else). It has been reloaded: please make the change again.'
    // a number as SQL Server casts a real to text (6 significant digits)
    const realText = n => String(Number(Math.fround(n).toPrecision(6)))
    const isNumber = s => /^[-+]?(\d+\.?\d*|\.\d+)$/.test(s)

    // the value as it is kept (text as GetViewValues shows it, or a lookup's Id), or null to clear it;
    // a long text is kept apart
    function parseValue(d, a, v) {
        const text = a.DataTypeId === 6 ? v.text ?? '' : (v.text ?? '').trim()
        if (text === '' && v.lookupId == null) return null
        const byName = name => candidates(d, a.Id).find(l => (l.Name ?? '').trim() === name.trim())
        switch (a.DataTypeId) {
            case 1:
                if (text.length > 80) throw new EditError('at most 80 characters.')
                return { value: text }
            case 2:
                if (!isNumber(text)) throw new EditError('not a number.')
                return { value: realText(Number(text)) }
            case 3: {
                const l = v.lookupId != null ? candidates(d, a.Id).find(x => x.Id === v.lookupId) : byName(text)
                if (!l) throw new EditError('not one of the choices.')
                return { value: l.Id }
            }
            case 4: {
                const ok = /^\d{4}-\d{2}-\d{2}$/.test(text) && new Date(text + 'T00:00:00Z').toISOString().startsWith(text)
                    && Number(text.slice(0, 4)) >= 1800 && Number(text.slice(0, 4)) <= 2200
                if (!ok) throw new EditError('not a date.')
                return { value: text }
            }
            case 6:
                return { value: 'Y', longText: text }
            case 7: {
                const m = /^\s*([<>])?\s*([-+]?(?:\d+\.?\d*|\.\d+))\s*$/.exec(text)
                if (m) {
                    const q = m[1] ? byName(m[1]) : null
                    if (m[1] && !q) throw new EditError(`'${m[1]}' can't qualify this number.`)
                    return { value: (q ? q.Name : '') + realText(Number(m[2])) }
                }
                const l = byName(text)
                if (!l) throw new EditError('a number, optionally starting with < or > (e.g. 42, <10, >5.5).')
                return { value: l.Id }
            }
            case 8: {
                const m = /^\s*(\d{1,2}):?(\d{2})\s*$/.exec(text)
                if (m) {
                    if (Number(m[1]) > 23 || Number(m[2]) > 59) throw new EditError('not a time (hh:mm).')
                    return { value: `${m[1].padStart(2, '0')}:${m[2]}` }
                }
                if (text.length > 80 || /\d/.test(text)) throw new EditError('a time (hh:mm), or a word such as PRE or POST.')
                return { value: text.toUpperCase() }
            }
            default:
                throw new EditError("can't be changed.")
        }
    }

    // SaveRow (remove false) or DeleteRow (remove true), on the patient's values in the page
    function editRow(d, body, remove) {
        try {
            const m = metadata(d)
            const view = m.views.get(Number(body.viewId))
            if (!view) throw new EditError(`View ${body.viewId} not found.`)
            const p = d.patients[body.entityId] ??= { v: {}, t: {} }
            const tableAttributes = d.tables.Attributes.filter(a => a.TableId === view.tableId).map(a => a.Id)
            const onView = new Map(view.viewAttributes.filter(a => a.tableId === view.tableId && !a.calculated)
                .map(a => [a.attributeId, m.attributes.get(a.attributeId)]))
            const dated = view.dateAttributeId > 0
            let seq = Number(body.seq), isNew = seq === 0
            if (!dated) {
                if (remove) throw new EditError('Rows can only be deleted from screens with dated rows.')
                if (seq > 1) throw new EditError('This screen has only one row.')
                seq = 1; isNew = false
            }
            const text = (id, s) => shown(d, (p.v[id] ?? [])[s - 1] ?? '')
            const rowCount = () => Math.max(0, ...tableAttributes.map(id => (p.v[id] ?? []).length))
            if (!isNew) {
                const before = new Map((body.original ?? []).map(o => [o.attributeId, o.text ?? '']))
                for (const id of onView.keys())
                    if (text(id, seq) !== (before.get(id) ?? '')) throw new EditError(changedMessage, true)
                if (dated && ![...onView.keys()].some(id => text(id, seq) !== '')) throw new EditError(changedMessage, true)
            }

            if (remove) {
                for (const id of tableAttributes) {
                    p.v[id]?.splice(seq - 1, 1)
                    const lt = p.t[id]
                    if (lt) p.t[id] = Object.fromEntries(Object.entries(lt).filter(([s]) => Number(s) !== seq)
                        .map(([s, t]) => [Number(s) > seq ? Number(s) - 1 : Number(s), t]))
                }
                return { ok: true, message: 'Row deleted.', seq: Math.max(1, seq - 1), conflict: false }
            }

            const errors = [], parsed = []
            for (const v of body.values ?? []) {
                const a = onView.get(v.attributeId)
                if (!a) throw new EditError(`Attribute ${v.attributeId} can't be changed on this screen.`)
                try { parsed.push([a, parseValue(d, a, v)]) } catch (e) { errors.push(`${a.Name}: ${e.message}`) }
            }
            if (dated) {
                const date = parsed.find(([a]) => a.Id === view.dateAttributeId)
                if ((isNew && !date?.[1]) || (date && !date[1])) errors.push('The date is required.')
            }
            if (errors.length) throw new EditError(errors.join(' '))
            if (!parsed.length) throw new EditError('Nothing to save.')

            if (isNew) seq = rowCount() + 1
            for (const [a, value] of parsed) {
                const arr = p.v[a.Id] ??= []
                while (arr.length < seq) arr.push(null)
                arr[seq - 1] = value ? value.value : null
                if (a.DataTypeId === 6) {
                    p.t[a.Id] ??= {}
                    if (value) p.t[a.Id][seq] = value.longText
                    else delete p.t[a.Id][seq]
                }
            }
            const newSeq = dated ? renumber(p, tableAttributes, view.dateAttributeId, seq, isNew) : seq
            return { ok: true, message: isNew ? 'Row added.' : 'Row saved.', seq: newSeq, conflict: false }
        } catch (e) {
            if (!(e instanceof EditError)) throw e
            return { ok: false, message: e.message, seq: Number(body.seq), conflict: e.conflict }
        }
    }

    // rows latest first by date (same date: as they were; a new row first); returns the row's new number
    function renumber(p, tableAttributes, dateAttributeId, seq, isNew) {
        const n = Math.max(0, ...tableAttributes.map(id => (p.v[id] ?? []).length))
        const rows = [...Array(n).keys()].map(i => i + 1)
            .filter(s => tableAttributes.some(id => (p.v[id] ?? [])[s - 1] != null))
        const date = s => (p.v[dateAttributeId] ?? [])[s - 1] ?? null
        rows.sort((a, b) => ((date(a) === null) - (date(b) === null))
            || (date(b) ?? '').localeCompare(date(a) ?? '')
            || ((isNew && b === seq) - (isNew && a === seq))
            || a - b)
        for (const id of tableAttributes) {
            const old = p.v[id]
            if (old) p.v[id] = rows.map(s => old[s - 1] ?? null)
            const lt = p.t[id]
            if (lt) p.t[id] = Object.fromEntries(rows.map((s, i) => [i + 1, lt[s]]).filter(([, t]) => t != null))
        }
        return rows.indexOf(seq) + 1
    }

    // ------------------------------------------------------------------ the admin page (AdminRepository.cs)

    // a refusal, shown by the admin page (the server's AdminException, a 400 with its message)
    const refuse = message => { throw new Error(message) }
    let metadataChanged = false

    const specOf = (d, name) => d.admin.tables.find(t => t.name.toLowerCase() === String(name).toLowerCase()) ?? refuse(`Unknown table '${name}'.`)
    const columnOf = (t, name) => t.columns.find(c => c.name.toLowerCase() === String(name).toLowerCase())
    const rowsOf = (d, t) => d.tables[t.name]
    const isText = c => ['varchar', 'nvarchar', 'char', 'nchar', 'text', 'ntext'].includes(c.sqlType)
    const sameKey = (t, row, key) => t.key.every(k => row[k] === key[k])

    // AdminRepository.Convert: a value from the page as the column's type; blank is null (or "" for a non-null text column)
    function convert(c, v) {
        let s = v === null || v === undefined ? null : typeof v === 'boolean' ? (v ? '1' : '0') : String(v)
        if (isText(c)) {
            if (s === null || s === '') return c.nullable ? null : ''
            if (c.maxLength > 0 && s.length > c.maxLength) refuse(`${c.name} is longer than ${c.maxLength} characters.`)
            return s
        }
        s = s?.trim()
        if (!s) return c.nullable ? null : refuse(`${c.name} is required.`)
        const whole = (min, max) => /^[-+]?\d+$/.test(s) && Number(s) >= min && Number(s) <= max ? Number(s) : null
        const number = () => /^[-+]?(\d+\.?\d*|\.\d+)([eE][-+]?\d+)?$/.test(s) ? Number(s) : null
        const value = {
            tinyint: () => whole(0, 255),
            smallint: () => whole(-32768, 32767),
            int: () => whole(-2147483648, 2147483647),
            bigint: () => whole(-Number.MAX_SAFE_INTEGER, Number.MAX_SAFE_INTEGER),
            real: () => number() === null ? null : Math.fround(number()),
            float: number,
            bit: () => ['1', 'true', 'True'].includes(s) ? true : ['0', 'false', 'False'].includes(s) ? false : null,
        }[c.sqlType] ?? (() => refuse(`${c.name} (${c.sqlType}) can't be edited here.`))
        const result = value()
        if (result !== null) return result
        refuse({
            tinyint: `${c.name} must be a whole number from 0 to 255.`,
            smallint: `${c.name} must be a whole number from -32768 to 32767.`,
            int: `${c.name} must be a whole number.`, bigint: `${c.name} must be a whole number.`,
            bit: `${c.name} must be yes or no.`,
        }[c.sqlType] ?? `${c.name} must be a number.`)
    }

    // the Extras of AdminRepository's Specs (read-only columns worked out for each row): keep in step
    const extras = {
        ViewAttributes: (d, r) => {
            const a = metadata(d).attributes.get(r.AttributeId)
            return { DisplayLength: a?.DisplayLength ?? null, Comment: a?.Comment ?? null }
        },
        MenuItems: (d, r) => ({ Edits: r.Function === 'SCRN' && (r.Flags & 32) === 32 ? 'Yes' : '' }),
    }

    // the References of AdminRepository's Specs (what stops a delete): keep in step
    const T = (d, name) => d.tables[name]
    const references = {
        EntityTypes: [
            ['index types', (d, id) => T(d, 'IndexTypes').some(r => r.EntityTypeId === id)],
            ['tables', (d, id) => T(d, 'Tables').some(r => r.EntityTypeId === id)],
            ['attributes', (d, id) => T(d, 'Attributes').some(r => r.EntityTypeId === id)],
            ['views', (d, id) => T(d, 'Views').some(r => r.EntityTypeId === id)],
            ['menus', (d, id) => T(d, 'Menus').some(r => r.EntityTypeId === id)],
            ['entities (data)', (d, id) => id === d.patientEntityTypeId && Object.keys(d.patients).length > 0],
        ],
        IndexTypes: [
            ['entity types (key or default index)', (d, id) => T(d, 'EntityTypes').some(r => r.KeyIndexTypeId === id || r.DefaultIndexTypeId === id)],
            ['index entries (data)', (d, id) => d.indexes.some(i => i[0] === id)],
        ],
        Tables: [
            ['attributes', (d, id) => T(d, 'Attributes').some(r => r.TableId === id)],
            ['views', (d, id) => T(d, 'Views').some(r => r.TableId === id)],
        ],
        Attributes: [
            ['views', (d, id) => T(d, 'ViewAttributes').some(r => r.AttributeId === id)],
            ['tables (as their date attribute)', (d, id) => T(d, 'Tables').some(r => r.DateAttributeId === id)],
            ['attributes (as their date attribute)', (d, id) => T(d, 'Attributes').some(r => r.DateAttributeId === id && r.Id !== id)],
            ['entity types (as their Id attribute)', (d, id) => T(d, 'EntityTypes').some(r => r.IdAttributeId === id)],
            // AdminRepository.Delete: the attribute's values, in its data type's value table
            [(d, id) => `values in ${metadata(d).dataTypes.get(metadata(d).attributes.get(id)?.DataTypeId)?.ValueTable ?? 'the value tables'} (data)`,
                (d, id) => Object.values(d.patients).some(p => (p.v[id] ?? []).some(v => v != null))],
        ],
        Views: [
            ['entity types (as their ID line)', (d, id) => T(d, 'EntityTypes').some(r => r.IdLineViewId === id)],
            ['index types (as their ID line)', (d, id) => T(d, 'IndexTypes').some(r => r.IdLineViewId === id)],
        ],
        LookupTypes: [
            ['lookups', (d, id) => T(d, 'Lookups').some(r => r.LookupTypeId === id)],
            ['attributes', (d, id) => T(d, 'Attributes').some(r => r.LookupTypeId === id)],
        ],
        Lookups: [
            ['values (data)', (d, id) => Object.values(d.patients).some(p => Object.values(p.v).some(vs => vs.includes(id)))],
        ],
        Menus: [
            ["other menus' items", (d, id) => T(d, 'MenuItems').some(r => (r.NextMenuId === id || r.StartMenuId === id) && r.MenuId !== id)],
            ['user starters (start menu)', (d, id) => d.userStarter.functionId === 1 && d.userStarter.parameter === id],
        ],
    }

    // query-string values other than q (and n) are exact-match column filters, e.g. ?ViewId=12 (Program.cs AdminFilters)
    const filtersOf = (query, skip) => [...query].filter(([k]) => !skip.includes(k.toLowerCase()))

    const adminGet = {
        // GetTables
        Tables: d => clone(d.admin.tables),

        // GetRows: one page, filtered by exact column values and a search term, with links' labels and the Extras
        Rows: (d, [table, page, nRows], query) => {
            const t = specOf(d, table)
            const n = Math.min(Math.max(Number(nRows) || 1, 1), 1000)
            let rows = rowsOf(d, t)
            for (const [name, text] of filtersOf(query, ['q'])) {
                const c = columnOf(t, name) ?? refuse(`Unknown column '${name}'.`)
                const v = convert(c, text)
                rows = rows.filter(r => r[c.name] === v)
            }
            const search = (query.get('q') ?? '').trim()
            if (search) {
                const id = /^[-+]?\d+$/.test(search) ? Number(search) : null
                const textColumns = [t.label, ...t.searchColumns].map(s => s && columnOf(t, s)).filter(c => c && isText(c))
                rows = rows.filter(r => (id !== null && r[t.key[t.key.length - 1]] === id) || textColumns.some(c => contains(r[c.name], search)))
            }
            const sorted = [...rows].sort((a, b) => t.key.reduce((x, k) => x || (a[k] - b[k]), 0))
            const pageRows = sorted.slice(Number(page) * n, Number(page) * n + n).map(r => {
                const row = { ...r }
                for (const c of t.columns.filter(c => c.link)) {
                    const target = specOf(d, c.link)
                    if (!target.label) continue
                    const linked = rowsOf(d, target).find(x => x[target.key[0]] === r[c.name])
                    row[c.name + '__label'] = linked?.[target.label] ?? null
                    if (target.searchColumns.length) row[c.name + '__detail'] = linked?.[target.searchColumns[0]] ?? null
                }
                return Object.assign(row, extras[t.name]?.(d, r) ?? {})
            })
            return { total: rows.length, rows: clone(pageRows) }
        },

        // GetOptions: Id and label pairs for a picker; label matches first
        Options: (d, [table], query) => {
            const t = specOf(d, table)
            if (!t.label || t.key.length !== 1) refuse(`${t.title} can't be picked from a list.`)
            const n = Math.min(Math.max(Number(query.get('n') ?? 30) || 30, 1), 200)
            const key = t.key[0], search = (query.get('q') ?? '').trim()
            const searchColumns = t.searchColumns.filter(s => { const c = columnOf(t, s); return c && isText(c) })
            const option = r => ({ id: r[key], label: r[t.label] == null ? null : String(r[t.label]), detail: searchColumns.length ? r[searchColumns[0]] ?? null : null })
            const rows = rowsOf(d, t)
            if (/^[-+]?\d+$/.test(search)) {
                const id = Number(search)
                return rows.filter(r => r[key] === id || String(r[key]).startsWith(search))
                    .sort((a, b) => ((b[key] === id) - (a[key] === id)) || a[key] - b[key]).slice(0, n).map(option)
            }
            const rank = r => startsWith(r[t.label], search) ? 0 : contains(r[t.label], search) ? 1 : 2
            return rows.filter(r => [t.label, ...searchColumns].some(c => contains(r[c] == null ? null : String(r[c]), search)))
                .sort((a, b) => (rank(a) - rank(b)) || compare(String(a[t.label] ?? ''), String(b[t.label] ?? ''))).slice(0, n).map(option)
        },

        // NextKey: the next Id, or the next Seq within the parent given (Seq-style keys start at 0, Ids at 1)
        NextKey: (d, [table], query) => {
            const t = specOf(d, table)
            const given = new Map(filtersOf(query, []).map(([k, v]) => [k.toLowerCase(), v]))
            const key = {}
            for (const k of t.key.slice(0, -1)) {
                const c = columnOf(t, k)
                if (!given.has(c.name.toLowerCase())) refuse(`${c.name} is needed to find the next ${t.key[t.key.length - 1]}.`)
                key[c.name] = convert(c, given.get(c.name.toLowerCase()))
            }
            const last = t.key[t.key.length - 1]
            const rows = rowsOf(d, t).filter(r => Object.entries(key).every(([k, v]) => r[k] === v))
            key[last] = rows.length ? Math.max(...rows.map(r => r[last])) + 1 : t.key.length > 1 ? 0 : 1
            return key
        },
    }

    const adminPost = {
        // Save: inserts a row (key null) or updates the row with that key (which the row may change)
        Save: (d, [table], body) => {
            const t = specOf(d, table)
            if (t.readOnly) refuse(`${t.title} can't be edited.`)
            const values = {}
            for (const c of t.columns) {
                if (body.row && Object.hasOwn(body.row, c.name)) values[c.name] = convert(c, body.row[c.name])
                else if (body.key == null) values[c.name] = convert(c, null)   // insert: missing = blank
            }
            for (const k of t.key) if (values[k] == null) refuse(`${k} is required.`)

            // links must point at something that exists (0 and negative values mean "none" in Proton)
            for (const c of t.columns.filter(c => c.link)) {
                const v = values[c.name]
                if (v == null || Number(v) <= 0) continue
                const target = specOf(d, c.link)
                if (!rowsOf(d, target).some(r => r[target.key[0]] === v))
                    refuse(`${c.name}: there is no ${target.singular.toLowerCase()} with Id ${v}.`)
            }

            const newKey = Object.fromEntries(t.key.map(k => [k, values[k]]))
            const keyText = Object.entries(newKey).map(([k, v]) => `${k} ${v}`).join(', ')
            let oldKey = null, keyChanged = true
            if (body.key != null) {
                oldKey = {}
                for (const k of t.key) {
                    if (!Object.hasOwn(body.key, k)) refuse(`The key ${k} of the row to update is missing.`)
                    oldKey[k] = convert(columnOf(t, k), body.key[k])
                }
                keyChanged = t.key.some(k => oldKey[k] !== values[k])
            }
            const rows = rowsOf(d, t)
            if (keyChanged && rows.some(r => sameKey(t, r, newKey)))
                refuse(`There is already a ${t.singular.toLowerCase()} with ${keyText}.`)

            if (oldKey === null) {
                // as INSERT: columns not in the spec's list stay as the table's other rows have them unset
                rows.push({ ...values })
            } else {
                const row = rows.find(r => sameKey(t, r, oldKey)) ?? refuse('That row no longer exists (deleted by someone else?).')
                Object.assign(row, values)
                // keep children pointing at a parent whose Id changed (e.g. a view's attributes and captions)
                if (keyChanged && t.key.length === 1)
                    for (const [child, column] of d.admin.cascades[t.name] ?? [])
                        for (const r of d.tables[child]) if (r[column] === oldKey[t.key[0]]) r[column] = values[t.key[0]]
            }
            changed(d)
            return newKey
        },

        // Delete: a row and its dependent rows; refused, listing what refers to it, if anything else uses the row
        Delete: (d, [table], key) => {
            const t = specOf(d, table)
            if (t.readOnly) refuse(`${t.title} can't be edited.`)
            const keyValues = {}
            for (const k of t.key) {
                if (!Object.hasOwn(key ?? {}, k)) refuse(`The key ${k} is missing.`)
                keyValues[k] = convert(columnOf(t, k), key[k])
            }
            const id = keyValues[t.key[0]]
            const usedBy = t.key.length === 1
                ? (references[t.name] ?? []).filter(([, used]) => used(d, id)).map(([what]) => typeof what === 'function' ? what(d, id) : what)
                : []
            if (usedBy.length) refuse(`This ${t.singular.toLowerCase()} can't be deleted: it is used by ${usedBy.join(', ')}.`)

            const rows = rowsOf(d, t)
            const i = rows.findIndex(r => sameKey(t, r, keyValues))
            if (i < 0) refuse('That row no longer exists (deleted by someone else?).')
            for (const [child, column] of d.admin.cascades[t.name] ?? [])
                d.tables[child] = d.tables[child].filter(r => r[column] !== id)
            rows.splice(i, 1)
            changed(d)
            return null
        },
    }

    // as Program.cs clears QuarkService's caches after an admin save: the screens are worked out again
    function changed(d) {
        d.metadata = null
        metadataChanged = true
    }

    // the admin page, over this one in a frame; going back shows the changes (main.js reloadMetadata)
    let adminFrame = null, adminPage = null
    async function openAdmin() {
        if (adminFrame) return
        adminPage ??= await (await unpack('photon-demo-admin')).text()
        adminFrame = document.createElement('iframe')
        adminFrame.title = 'Photon admin'
        adminFrame.style.cssText = 'position:fixed;inset:0;width:100%;height:100%;border:0;z-index:10000;background:#fff'
        adminFrame.srcdoc = adminPage
        document.body.appendChild(adminFrame)
    }
    function closeAdmin() {
        adminFrame?.remove()
        adminFrame = null
        if (metadataChanged) {
            metadataChanged = false
            window.dispatchEvent(new Event('photon-metadata-changed'))
        }
    }

    // ------------------------------------------------------------------ requests

    // "ViewValues/513,7,0" → route ViewValues, arguments ["513", "7", "0"]; "Indexes/1,0,19/SMI" → search "SMI";
    // "Admin/Rows/Views,0,25?q=x" → admin route Rows, arguments ["Views", "0", "25"], query q=x
    function parse(url) {
        const [path, search] = url.split('?')
        const parts = path.split('/')
        const isAdmin = parts[0].toLowerCase() === 'admin'
        if (isAdmin) parts.shift()
        const name = parts[0]
        const args = (parts[1] ?? '').split(',').filter(s => s !== '').map(decodeURIComponent)
        const rest = parts.length > 2 ? decodeURIComponent(parts.slice(2).join('/')) : undefined
        return { isAdmin, name, args, rest, query: new URLSearchParams(search ?? '') }
    }
    const find = (table, name, url) => Object.entries(table).find(([k]) => k.toLowerCase() === name.toLowerCase())?.[1]
        ?? refuse(`The demonstration does not support ${url}`)

    window.photonApi = {
        async get(url) {
            const d = await ready
            const { isAdmin, name, args, rest, query } = parse(url)
            return isAdmin ? find(adminGet, name, url)(d, args, query) : find(routes, name, url)(d, args, rest)
        },
        async post(url, body) {
            const d = await ready
            const { isAdmin, name, args } = parse(url)
            return isAdmin ? find(adminPost, name, url)(d, args, body) : find(postRoutes, name, url)(d, body)
        },
        openAdmin,
        closeAdmin,
    }
})()
