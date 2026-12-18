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

        // the AttributeUse procedure (worked out when the page was built)
        AttributeUse: (d, [attributeId]) => clone(d.attributeUse[attributeId] ?? { nEntities: 0, latest: '0001-01-01', perEntity: 1 }),
    }

    const postRoutes = {
        // Program.cs POST /login: only the Proton password; no Windows or network login
        login: (d, body) => body?.pPwd === d.password
            ? { message: 'Login successful, loading...', isAuthenticated: true, isAdmin: false, userStarter: { ...clone(d.userStarter), menu: clone(d.menus[d.userStarter.menuId]) } }
            : { message: 'Password does not match any in Proton.', isAuthenticated: false, isAdmin: false, userStarter: null },
        // nothing is saved in the demo (the server only stages edits too)
        BatchUpdate: () => ({ message: 'Changes are not saved in the demonstration' }),
        RunQuark: () => ({ ok: false, error: 'Quark procedures are not available in the demonstration', reports: [], warnings: [] }),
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
