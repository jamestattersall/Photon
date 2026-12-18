// Photon single-file demo: answers main.js's API requests from data embedded in the page,
// in place of Photon's server (Program.cs / ProtonRepository.cs). Built into the page by
// DemoBuilder (Output=Html). Each endpoint returns what the server would; the comments name
// the server code it mirrors, so the two can be kept in step.
(() => {
    'use strict'

    // the data: gzipped JSON, base64, in <script id="photon-demo-data"> (HtmlWriter.cs)
    const ready = (async () => {
        const base64 = document.getElementById('photon-demo-data').textContent.trim()
        const bytes = Uint8Array.fromBase64 ? Uint8Array.fromBase64(base64)
            : Uint8Array.from(atob(base64), c => c.charCodeAt(0))
        const stream = new Blob([bytes]).stream().pipeThrough(new DecompressionStream('gzip'))
        const d = await new Response(stream).json()
        d.viewsById = new Map(d.entityTypes.flatMap(t => t.views).map(v => [v.id, v]))
        d.allViewAttributes = new Map(d.viewAttributeIds.map(([viewId, ids]) => [viewId, ids]))
        return d
    })()

    const clone = x => JSON.parse(JSON.stringify(x))
    const compare = (a, b) => a.localeCompare(b, 'en', { sensitivity: 'base' })   // as SQL's case-insensitive collation

    // a patient's values of one attribute: index i holds row (Seq) i + 1, as text (as GetViewValues returns it)
    const values = (d, entityId, attributeId) => d.patients[entityId]?.v[attributeId] ?? []

    // the lookups an attribute may take: its lookup type, or for type -1 (Proton's dictionary) Ids Min..Max
    function candidates(d, attributeId) {
        const a = d.attributes[attributeId]
        if (!a) return []
        if (a.lookupTypeId > 0) return d.lookups.filter(l => l[1] === a.lookupTypeId)
        if (a.lookupTypeId === -1 && a.min != null && a.max != null) return d.lookups.filter(l => l[1] === -1 && l[0] >= a.min && l[0] <= a.max)
        return []
    }

    // "dd.MM.yyyy" etc. applied to "yyyy-mm-dd" (GetEntityIdLine uses FORMAT(value, Attributes.Format))
    function formatDate(iso, format) {
        if (!format) return iso
        const [y, m, dd] = iso.split('-')
        return format.replace('yyyy', y).replace('yy', y.substring(2)).replace('MM', m).replace('dd', dd)
    }

    const routes = {
        // Program.cs GET /user: here, no Windows login
        user: d => ({ userName: 'demo', requireNetworkLogin: false, loginMessage: d.loginMessage }),

        // ProtonRepository.GetEntityTypes
        EntityTypes: d => clone(d.entityTypes),

        // ProtonRepository.GetMenu (items already filtered as the server filters them)
        Menu: (d, [id]) => clone(d.menus[id] ?? { id: Number(id), name: '', menuItems: [] }),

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
        IdValues: (d, [entityId]) => d.idLine.flatMap(a => {
            const text = values(d, entityId, a.attributeId)[0]
            if (text == null) return []
            return [{ text: a.dataTypeId === 4 ? formatDate(text, a.format) : text, x: a.x, y: 0, dataTypeId: 0, attributeId: 0 }]
        }),

        // GetViewValues: the view's attributes, rows page * NRows + 1 to page * NRows + NRows
        ViewValues: (d, [viewId, entityId, page]) => {
            const view = d.viewsById.get(Number(viewId))
            if (!view) return []
            const first = Number(page) * view.nRows   // index of row page * NRows + 1
            const result = []
            for (const attributeId of d.allViewAttributes.get(view.id) ?? []) {
                const vs = values(d, entityId, attributeId)
                for (let i = first; i < first + view.nRows && i < vs.length; i++)
                    if (vs[i] != null) result.push({ attributeId, seq: i + 1, text: vs[i] })
            }
            return result
        },

        // ProtonRepository.NPages: pages of the view's table (by its date attribute); 0 for one-row (static) views
        NPages: (d, [viewId, entityId]) => {
            const view = d.viewsById.get(Number(viewId))
            if (!view?.dateAttributeId) return 0
            const rows = values(d, entityId, view.dateAttributeId).length
            return rows === 0 ? 0 : Math.ceil(rows / view.nRows)
        },

        // ProtonRepository.GetDatedValues: an attribute's numbers with their row's date, oldest first
        DatedValues: (d, [entityId, attributeId]) => {
            const a = d.attributes[attributeId]
            const dateAttributeId = d.tableDates[a?.tableId]
            if (!dateAttributeId) return []
            const numbers = values(d, entityId, attributeId), dates = values(d, entityId, dateAttributeId)
            const result = []
            numbers.forEach((n, i) => {
                const value = Number.parseFloat(n)
                if (n != null && dates[i] != null && !Number.isNaN(value)) result.push({ date: dates[i], value })
            })
            return result.sort((x, y) => x.date.localeCompare(y.date))
        },

        // ProtonRepository.GetLongText
        LongText: (d, [entityId, attributeId, seq]) =>
            ({ text: d.patients[entityId]?.t[attributeId]?.[seq] ?? 'String not found.' }),

        // ProtonRepository.GetLookups: by name, a page at a time
        Lookups: (d, [attributeId, page, nRows]) => {
            const n = Number(nRows), start = Number(page) * n
            return candidates(d, attributeId).sort((a, b) => compare(a[2], b[2]))
                .slice(start, start + n).map(l => ({ id: l[0], name: l[2] }))
        },

        // ProtonRepository.GetAttributeConfig: the attribute and its first 20 lookups
        AttributeConfig: (d, [attributeId]) => {
            const a = d.attributes[attributeId]
            if (!a) return null
            const { tableId, dataTypeId, format, ...config } = a
            return { ...config, lookups: candidates(d, attributeId).slice(0, 20).map(l => ({ id: l[0], name: l[2] })) }
        },

        // ProtonRepository.GetLookupInfo: for the lookup picker, all of them when few (Program.cs: 150)
        LookupInfo: (d, [attributeId]) => {
            const c = candidates(d, attributeId)
            return {
                count: c.length,
                maxLength: c.reduce((m, l) => Math.max(m, l[2].length), 0),
                items: c.length <= 150 ? [...c].sort((a, b) => compare(a[2], b[2])).map(lookupItem) : null,
            }
        },

        // ProtonRepository.SearchLookups: name containing the term or code starting with it; names starting with it first
        LookupSearch: (d, [attributeId, nRows], term) => {
            const t = (term ?? '').trim().toLowerCase()
            const starts = l => l[2].toLowerCase().startsWith(t)
            return candidates(d, attributeId)
                .filter(l => l[2].toLowerCase().includes(t) || (l[3] ?? '').toLowerCase().startsWith(t))
                .sort((a, b) => (starts(b) - starts(a)) || compare(a[2], b[2]))
                .slice(0, Number(nRows) || 200)
                .map(lookupItem)
        },

        // the AttributeUse procedure (worked out when the page was built)
        AttributeUse: (d, [attributeId]) => clone(d.attributeUse[attributeId] ?? { nEntities: 0, latest: '0001-01-01', perEntity: 1 }),
    }

    const postRoutes = {
        // Program.cs POST /login: only the Proton password; no Windows or network login. The demo user may
        // change values: the changes last until the page is reloaded (the file itself isn't changed)
        login: (d, body) => body?.pPwd === d.password
            ? { message: 'Login successful, loading...', isAuthenticated: true, isAdmin: false, canEdit: true, userStarter: { ...clone(d.userStarter), menu: clone(d.menus[d.userStarter.menuId]) } }
            : { message: 'Password does not match any in Proton.', isAuthenticated: false, isAdmin: false, canEdit: false, userStarter: null },
        SaveRow: (d, body) => editRow(d, body, false),
        DeleteRow: (d, body) => editRow(d, body, true),
        RunQuark: () => ({ ok: false, error: 'Quark procedures are not available in the demonstration', reports: [], warnings: [] }),
    }

    // ------------------------------------------------------------------ changing values (ValueEditor.cs)

    const lookupItem = l => ({ id: l[0], name: l[2], code: l[3] ?? null })
    class EditError extends Error {
        constructor(message, conflict = false) { super(message); this.conflict = conflict }
    }
    const changedMessage = 'This row has been changed since it was shown (perhaps by someone else). It has been reloaded: please make the change again.'
    // a number as SQL Server casts a real to text (6 significant digits)
    const realText = n => String(Number(Math.fround(n).toPrecision(6)))
    const isNumber = s => /^[-+]?(\d+\.?\d*|\.\d+)$/.test(s)

    // the text GetViewValues would show for the value, or null to clear it; long texts are kept apart
    function parseValue(d, a, v) {
        const text = a.dataTypeId === 6 ? v.text ?? '' : (v.text ?? '').trim()
        if (text === '' && v.lookupId == null) return null
        const byName = name => candidates(d, a.id).find(l => l[2].trim() === name.trim())
        switch (a.dataTypeId) {
            case 1:
                if (text.length > 80) throw new EditError('at most 80 characters.')
                return { text }
            case 2:
                if (!isNumber(text)) throw new EditError('not a number.')
                return { text: realText(Number(text)) }
            case 3: {
                const l = v.lookupId != null ? candidates(d, a.id).find(x => x[0] === v.lookupId) : byName(text)
                if (!l) throw new EditError('not one of the choices.')
                return { text: l[2] }
            }
            case 4: {
                const ok = /^\d{4}-\d{2}-\d{2}$/.test(text) && new Date(text + 'T00:00:00Z').toISOString().startsWith(text)
                if (!ok) throw new EditError('not a date.')
                return { text }
            }
            case 6:
                return { text: 'Y', longText: text }
            case 7: {
                const m = /^\s*([<>])?\s*([-+]?(?:\d+\.?\d*|\.\d+))\s*$/.exec(text)
                if (m) {
                    const q = m[1] ? byName(m[1]) : null
                    if (m[1] && !q) throw new EditError(`'${m[1]}' can't qualify this number.`)
                    return { text: (q ? q[2] : '') + realText(Number(m[2])) }
                }
                const l = byName(text)
                if (!l) throw new EditError('a number, optionally starting with < or > (e.g. 42, <10, >5.5).')
                return { text: l[2] }
            }
            case 8: {
                const m = /^\s*(\d{1,2}):?(\d{2})\s*$/.exec(text)
                if (m) {
                    if (Number(m[1]) > 23 || Number(m[2]) > 59) throw new EditError('not a time (hh:mm).')
                    return { text: `${m[1].padStart(2, '0')}:${m[2]}` }
                }
                if (text.length > 80 || /\d/.test(text)) throw new EditError('a time (hh:mm), or a word such as PRE or POST.')
                return { text: text.toUpperCase() }
            }
            default:
                throw new EditError("can't be changed.")
        }
    }

    // SaveRow (remove false) or DeleteRow (remove true), on the patient's values in the page
    function editRow(d, body, remove) {
        try {
            const view = d.viewsById.get(Number(body.viewId))
            if (!view) throw new EditError(`View ${body.viewId} not found.`)
            const p = d.patients[body.entityId] ??= { v: {}, t: {} }
            const tableAttributes = Object.values(d.attributes).filter(a => a.tableId === view.tableId).map(a => a.id)
            const onView = new Map(view.viewAttributes.filter(a => a.tableId === view.tableId).map(a => [a.attributeId, d.attributes[a.attributeId]]))
            const dated = view.dateAttributeId > 0
            let seq = Number(body.seq), isNew = seq === 0
            if (!dated) {
                if (remove) throw new EditError('Rows can only be deleted from screens with dated rows.')
                if (seq > 1) throw new EditError('This screen has only one row.')
                seq = 1; isNew = false
            }
            const text = (id, s) => (p.v[id] ?? [])[s - 1] ?? ''
            const rowCount = () => Math.max(0, ...tableAttributes.map(id => (p.v[id] ?? []).length))
            if (!isNew) {
                const shown = new Map((body.original ?? []).map(o => [o.attributeId, o.text ?? '']))
                for (const id of onView.keys())
                    if (text(id, seq) !== (shown.get(id) ?? '')) throw new EditError(changedMessage, true)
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
                try { parsed.push([a, parseValue(d, a, v)]) } catch (e) { errors.push(`${a.name}: ${e.message}`) }
            }
            if (dated) {
                const date = parsed.find(([a]) => a.id === view.dateAttributeId)
                if ((isNew && !date?.[1]) || (date && !date[1])) errors.push('The date is required.')
            }
            if (errors.length) throw new EditError(errors.join(' '))
            if (!parsed.length) throw new EditError('Nothing to save.')

            if (isNew) seq = rowCount() + 1
            for (const [a, value] of parsed) {
                const arr = p.v[a.id] ??= []
                while (arr.length < seq) arr.push(null)
                arr[seq - 1] = value ? value.text : null
                if (a.dataTypeId === 6) {
                    p.t[a.id] ??= {}
                    if (value) p.t[a.id][seq] = value.longText
                    else delete p.t[a.id][seq]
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

    // "ViewValues/513,7,0" → route ViewValues, arguments ["513", "7", "0"]; "Indexes/1,0,19/SMI" → search "SMI"
    function parse(url) {
        const [path] = url.split('?')
        const parts = path.split('/')
        const name = parts[0]
        const args = (parts[1] ?? '').split(',').filter(s => s !== '')
        const rest = parts.length > 2 ? decodeURIComponent(parts.slice(2).join('/')) : undefined
        return { name, args, rest }
    }

    window.photonApi = {
        async get(url) {
            const d = await ready
            const { name, args, rest } = parse(url)
            const route = Object.entries(routes).find(([k]) => k.toLowerCase() === name.toLowerCase())?.[1]
            if (!route) throw new Error(`The demonstration does not support ${url}`)
            return route(d, args, rest)
        },
        async post(url, body) {
            const d = await ready
            const route = Object.entries(postRoutes).find(([k]) => k.toLowerCase() === url.toLowerCase())?.[1]
            if (!route) throw new Error(`The demonstration does not support ${url}`)
            return route(d, body)
        },
    }
})()
