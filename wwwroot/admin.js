import { createApp, reactive } from './petite-vue.js?module'

// Admin page: create, edit and delete Proton metadata through the /Admin endpoints (AdminRepository.cs).
// Relative URLs, so the page works under an IIS sub-application (see main.js).
// (the single-file demo's admin page, an about:srcdoc frame, has no base URL and fetches nothing)
const BASE_URL = window.photonApi ? '' : new URL('.', window.location.href).href
const PAGE_SIZE = 25
const CHILD_ROWS = 500
// child rows the server deletes with their parent (AdminRepository Cascade)
const CASCADES = { Views: 'Its attributes and captions are deleted too.', Menus: 'Its items are deleted too.' }

async function api(url, body) {
    // the single-file demo answers in the page (DemoBuilder Web/demo-api.js); a refusal is thrown with its message
    if (window.photonApi) return body === undefined ? window.photonApi.get(url) : window.photonApi.post(url, body)
    const response = await fetch(BASE_URL + url, body === undefined
        ? { method: 'GET', credentials: 'include', headers: { 'Accept': 'application/json' } }
        : {
            method: 'POST', credentials: 'include', body: JSON.stringify(body),
            headers: { 'Accept': 'application/json', 'Content-Type': 'application/json' }
        })
    if (response.status === 401 || response.status === 403) {
        ui.status = 'denied'
        throw new Error('Not authorised')
    }
    const text = await response.text()
    const data = text ? JSON.parse(text) : null
    if (!response.ok) throw new Error(data?.message ?? data?.detail ?? `Request failed (${response.status})`)
    return data
}

const query = params => {
    const s = new URLSearchParams()
    for (const [k, v] of Object.entries(params)) if (v !== undefined && v !== null && v !== '') s.append(k, v)
    const q = s.toString()
    return q ? '?' + q : ''
}

const toText = v => v === null || v === undefined ? '' : String(v)

let ui = null          // the template's scope, set by init (see the end of this file)
let searchTimer = null
let optionTimers = {}
let pickerTimer = null
const PICKER_ROWS = 100

const admin = reactive({
    status: 'loading',   // loading | denied | ready
    message: '',
    tables: [],
    table: null,         // table spec shown in the list
    list: { rows: [], total: 0, page: 0, search: '', loading: false },
    stack: [],           // editors: the last one is shown; earlier ones are the breadcrumb
    options: {},         // datalist options, by column key
    flash: '',
    dragging: null,      // the layout row being dragged (ViewAttributes/ViewCaptions), for styling

    get listed() { return this.tables.filter(t => t.listed) },
    get editor() { return this.stack.length ? this.stack[this.stack.length - 1] : null },
    get nPages() { return Math.max(1, Math.ceil(this.list.total / PAGE_SIZE)) },

    spec(name) { return this.tables.find(t => t.name.toLowerCase() === name.toLowerCase()) },

    async init() {
        ui = this
        try {
            this.tables = await api('Admin/Tables')
            this.status = 'ready'
            const first = (location.hash.slice(1) && this.spec(location.hash.slice(1))) || this.listed[0]
            if (first) this.openTable(first)
        } catch (e) {
            console.log(e.message)
            if (this.status !== 'denied') { this.status = 'error'; this.message = e.message }
        }
    },

    // ---- list ----
    openTable(t) {
        this.table = t
        this.stack = []
        this.list = { rows: [], total: 0, page: 0, search: '', loading: false }
        // the table in the URL, to come back to it; not allowed in the single-file demo's frame (about:srcdoc)
        try { history.replaceState(null, '', '#' + t.name) } catch { }
        this.loadList()
    },
    async loadList() {
        this.list.loading = true
        try {
            const page = await api(`Admin/Rows/${this.table.name},${this.list.page},${PAGE_SIZE}` + query({ q: this.list.search }))
            this.list.rows = page.rows
            this.list.total = page.total
        } catch (e) {
            this.message = e.message
            console.log(e.message)
        }
        this.list.loading = false
    },
    searchChanged() {
        clearTimeout(searchTimer)
        searchTimer = setTimeout(() => { this.list.page = 0; this.loadList() }, 300)
    },
    goPage(delta) {
        const p = this.list.page + delta
        if (p < 0 || p >= this.nPages) return
        this.list.page = p
        this.loadList()
    },

    // columns shown in a grid: all but the parent link (for a child grid) and long text, then the
    // spec's GridExtras (computed, e.g. a view attribute's attribute Comment)
    gridColumns(t, hide) {
        return t.columns.filter(c => c.name !== hide && !(c.isText && (c.maxLength ?? -1) < 0))
            .concat((t.gridExtras ?? []).map(name => ({ name, extra: true })))
    },
    cell(row, c) {
        const v = toText(row[c.name])
        const label = row[c.name + '__label']
        return label ? `${v} ${label}` : v
    },
    rowTitle(t, row) {
        const key = t.key.map(k => row[k]).join('/')
        const label = t.label ? toText(row[t.label]) : ''
        return `${t.singular} ${key}${label ? ': ' + label : ''}`
    },

    // ---- editors ----
    async edit(t, row) {
        const values = {}
        const labels = {}
        const details = {}
        for (const c of t.columns) {
            values[c.name] = toText(row[c.name])
            if (row[c.name + '__label'] !== undefined) labels[c.name] = row[c.name + '__label']
            if (row[c.name + '__detail'] !== undefined) details[c.name] = toText(row[c.name + '__detail'])
        }
        const key = Object.fromEntries(t.key.map(k => [k, row[k]]))
        const ed = reactive({ table: t, isNew: false, key, values, labels, details, extras: row, error: '', busy: false, children: [], picker: null })
        this.stack.push(ed)
        this.flash = ''
        this.loadChildren(ed)
    },
    async create(t, preset = {}) {
        const values = {}
        for (const c of t.columns) values[c.name] = toText(preset[c.name])
        const ed = reactive({ table: t, isNew: true, key: null, values, labels: {}, details: {}, extras: {}, error: '', busy: false, children: [], picker: null })
        this.stack.push(ed)
        this.flash = ''
        try {
            // a free key: next Id, or next Seq within the parent
            const parent = Object.fromEntries(t.key.slice(0, -1).map(k => [k, values[k]]))
            const key = await api(`Admin/NextKey/${t.name}` + query(parent))
            for (const [k, v] of Object.entries(key)) ed.values[k] = toText(v)
        } catch (e) {
            ed.error = e.message
            console.log(e.message)
        }
        for (const c of t.columns) if (c.link && ed.values[c.name]) this.resolveLabel(ed, c)
    },
    async loadChildren(ed) {
        if (ed.isNew || ed.table.key.length !== 1) { ed.children = []; return }
        const id = ed.key[ed.table.key[0]]
        ed.children = ed.table.children.map(ch => ({ ...ch, spec: this.spec(ch.table), rows: [], total: 0 }))
        await Promise.all(ed.children.map(async ch => {
            if (!ch.spec) return
            try {
                const page = await api(`Admin/Rows/${ch.table},0,${CHILD_ROWS}` + query({ [ch.column]: id }))
                ch.rows = page.rows
                ch.total = page.total
            } catch (e) {
                ed.error = e.message
                console.log(e.message)
            }
        }))
    },
    addChild(ed, ch) {
        this.create(ch.spec, { [ch.column]: ed.key[ed.table.key[0]] })
    },
    back(n = 1) {
        this.stack.splice(this.stack.length - n, n)
        this.flash = ''
        if (this.editor) this.refreshEditor(this.editor)
        else this.loadList()
    },
    backTo(i) { this.back(this.stack.length - 1 - i) },
    closeAll() { this.back(this.stack.length) },

    // re-read an editor's row (after a child changed) and its children
    async refreshEditor(ed) {
        if (ed.isNew) return
        try {
            const page = await api(`Admin/Rows/${ed.table.name},0,1` + query(ed.key))
            const row = page.rows[0]
            if (row) {
                for (const c of ed.table.columns) ed.values[c.name] = toText(row[c.name])
                for (const c of ed.table.columns) if (row[c.name + '__label'] !== undefined) ed.labels[c.name] = row[c.name + '__label']
                for (const c of ed.table.columns) if (row[c.name + '__detail'] !== undefined) ed.details[c.name] = toText(row[c.name + '__detail'])
                ed.extras = row
            }
        } catch (e) {
            ed.error = e.message
            console.log(e.message)
        }
        this.loadChildren(ed)
    },

    async save(ed) {
        ed.error = ''
        ed.busy = true
        try {
            const key = await api(`Admin/Save/${ed.table.name}`, { key: ed.key, row: ed.values })
            const wasNew = ed.isNew
            ed.key = key
            ed.isNew = false
            this.flash = wasNew ? `${ed.table.singular} created.` : 'Saved.'
            await this.refreshEditor(ed)
        } catch (e) {
            ed.error = e.message
            console.log(e.message) }
        ed.busy = false
    },
    async remove(ed) {
        if (!confirm(`Delete ${this.rowTitle(ed.table, ed.values)}?` +
            (CASCADES[ed.table.name] ? '\n\n' + CASCADES[ed.table.name] : ''))) return
        ed.error = ''
        ed.busy = true
        try {
            await api(`Admin/Delete/${ed.table.name}`, ed.key)
            this.back()
            this.flash = `${ed.table.singular} deleted.`
        } catch (e) {
            ed.error = e.message
            console.log(e.message)
}
        ed.busy = false
    },

    // ---- link fields: a number with a datalist of matching names ----
    optionsKey(ed, c) { return `${this.stack.indexOf(ed)}-${c.name}` },
    linkInput(ed, c) {
        const k = this.optionsKey(ed, c)
        clearTimeout(optionTimers[k])
        optionTimers[k] = setTimeout(async () => {
            try { this.options[k] = await api(`Admin/Options/${c.link}` + query({ q: ed.values[c.name] })) } catch (e) {
                console.log(e.message)
            }
            this.resolveLabel(ed, c)
        }, 250)
    },
    async resolveLabel(ed, c) {
        const v = ed.values[c.name].trim()
        if (!/^-?\d+$/.test(v) || Number(v) <= 0) { ed.labels[c.name] = ''; ed.details[c.name] = ''; return }
        try {
            const found = (await api(`Admin/Options/${c.link}` + query({ q: v }))).find(o => String(o.id) === v)
            ed.labels[c.name] = found ? found.label : '(not found)'
            ed.details[c.name] = found ? toText(found.detail) : ''
        } catch (e) {
            console.log(e.message)
        }
    },
    // ---- Find: search a link field's table by name and click a result to fill in its Id ----
    openPicker(ed, c) {
        if (ed.picker?.column === c.name) { ed.picker = null; return }
        ed.picker = { column: c.name, link: c.link, q: '', results: [], loading: false, error: '' }
        this.pickerSearch(ed, 0)
    },
    pickerSearch(ed, delay = 250) {
        const p = ed.picker
        if (!p) return
        clearTimeout(pickerTimer)
        pickerTimer = setTimeout(async () => {
            p.loading = true
            const q = p.q
            try {
                const results = await api(`Admin/Options/${p.link}` + query({ q, n: PICKER_ROWS }))
                if (ed.picker === p && p.q === q) { p.results = results; p.error = '' }
            } catch (e) {
                p.error = e.message
                console.log(e.message)
            }
            p.loading = false
        }, delay)
    },
    pick(ed, c, o) {
        ed.values[c.name] = String(o.id)
        ed.labels[c.name] = o.label
        ed.details[c.name] = toText(o.detail)
        ed.picker = null
    },
    pickFirst(ed, c) {
        const first = ed.picker?.results[0]
        if (first) this.pick(ed, c, first)
    },

    openLink(ed, c) {
        const t = this.spec(c.link)
        const v = ed.values[c.name]
        if (!t || !v || Number(v) <= 0) return
        api(`Admin/Rows/${t.name},0,1` + query({ [t.key[0]]: v }))
            .then(page => page.rows[0] && this.edit(t, page.rows[0]))
            .catch(e => {
                ed.error = e.message
                console.log(e.message)
            })
    },
    inputMode(c) { return c.isText ? 'text' : (c.sqlType === 'real' || c.sqlType === 'float' ? 'decimal' : 'numeric') },
    // a named bit of a flags column (the spec's Bits), as a checkbox that sets or clears it in the field
    hasBit(ed, c, b) { return ((Number(ed.values[c.name]) || 0) & b.value) === b.value },
    setBit(ed, c, b, on) {
        const v = Number(ed.values[c.name]) || 0
        ed.values[c.name] = String(on ? v | b.value : v & ~b.value)
    },

    // ---- drag an item in the layout preview to move it: X/Y follow the pointer in whole character
    // cells and are saved on release; a press without a move opens the item's editor instead ----
    dragStart(ed, it, e) {
        if (e.button !== 0 || it.spec.readOnly) return
        e.preventDefault()
        const screen = e.currentTarget.closest('.screen')
        // one character cell: measure ten characters in the screen's font, and its line height
        const probe = document.createElement('span')
        probe.style.cssText = 'position:absolute;visibility:hidden;white-space:pre'
        probe.textContent = '0000000000'
        screen.appendChild(probe)
        const cellW = probe.getBoundingClientRect().width / 10
        const cellH = probe.getBoundingClientRect().height
        probe.remove()

        const row = it.row
        const d = { startX: e.clientX, startY: e.clientY, origX: Number(row.X), origY: Number(row.Y), moved: false }
        const move = ev => {
            const dx = Math.round((ev.clientX - d.startX) / cellW)
            const dy = Math.round((ev.clientY - d.startY) / cellH)
            if (dx || dy) d.moved = true
            if (!d.moved) return
            row.X = Math.min(79, Math.max(0, d.origX + dx))
            row.Y = Math.min(19, Math.max(0, d.origY + dy))
        }
        const up = () => {
            window.removeEventListener('pointermove', move)
            window.removeEventListener('pointerup', up)
            window.removeEventListener('pointercancel', up)
            this.dragging = null
            if (!d.moved) { this.edit(it.spec, row); return }
            if (Number(row.X) !== d.origX || Number(row.Y) !== d.origY) this.saveMove(ed, it, d.origX, d.origY)
        }
        window.addEventListener('pointermove', move)
        window.addEventListener('pointerup', up)
        window.addEventListener('pointercancel', up)
        this.dragging = row
    },
    async saveMove(ed, it, origX, origY) {
        const spec = it.spec
        const row = it.row
        const values = Object.fromEntries(spec.columns.map(c => [c.name, toText(row[c.name])]))
        const key = Object.fromEntries(spec.key.map(k => [k, row[k]]))
        ed.error = ''
        try {
            await api(`Admin/Save/${spec.name}`, { key, row: values })
            this.flash = `${spec.singular} ${row.Seq} moved to ${row.X},${row.Y}.`
        } catch (e) {
            row.X = origX
            row.Y = origY
            ed.error = e.message
            console.log(e.message)
        }
    },

    // ---- view layout preview (Views editor) ----
    preview(ed) {
        if (ed.table.name !== 'Views') return null
        const atts = ed.children.find(c => c.table === 'ViewAttributes')
        const caps = ed.children.find(c => c.table === 'ViewCaptions')
        if (!atts || !caps) return null
        const nRows = Math.max(1, Number(ed.values.NRows) || 1)
        const items = []
        for (const r of caps.rows) items.push({ kind: 'caption', x: r.X, y: r.Y, text: toText(r.Caption), title: `Caption ${r.Seq}`, spec: caps.spec, row: r })
        for (const r of atts.rows) {
            const len = Math.max(1, Number(r.DisplayLength) || toText(r.AttributeId__label).length || 4)
            for (let i = 0; i < Math.max(1, Math.min(nRows, 20 - r.Y)); i++) {
                items.push({ kind: i ? 'repeat' : 'attribute', x: r.X, y: r.Y + i, len, title: `${r.AttributeId} ${toText(r.AttributeId__label)} (seq ${r.Seq}, ${r.X},${r.Y})`, spec: atts.spec, row: r })
            }
        }
        return items
    },
})

// v-scope copies admin's fields into a new scope object that the template reads, so state
// must be changed through that scope: init runs from @vue:mounted (this = the scope), not admin.init().
createApp({ admin }).mount()
