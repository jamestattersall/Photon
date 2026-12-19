import { createApp, reactive } from './petite-vue.js?module' // 'https://unpkg.com/petite-vue?module'
import { graphics } from './graphics.js'



let mainValuesRequest = 0 // latest ViewValues request; older responses are ignored

const app = reactive({
    charWidth: 12, // number of arbitary screen units in one monotype character width
    fontSize: 20,  // a.k.a font height = charWidth * 5/3 for monotype font
    lineHeight: 24, // space between lines = charWidth * 2 on a DEC VT-100
    // Changing values, a row at a time (AuthSettings:EditRoles). isEditable: the screen is in change
    // mode (rows can be picked); rowEdit: the row being changed, { seq, isNew, draft, original, errors };
    // picker: the open lookup picker. editMessage: shown on line 20 while changing.
    canEdit: false,
    rowEdit: null,
    picker: null,
    editMessage: '',
    editMenuBackup: null,
    highlightSeq: 0,
    longTextEdit: null, // the attribute whose long text the text editor (mainMode 3) is changing
    requireNetworkLogin: false,
    entityType: {},
    view: {},
    views: [],
    attribute: {},
    valuesMap: [],
    value: {},
    viewsPage: 0,
    viewSearch: '',
    indexType: {},
    indexTypePage: 0,
    indexes: [],
    indexesPage: 0,
    indexSearch: '',
    entityTypes: [],
    entityId: 0,
    idValues: [],
    page: 0,
    nPages: 0,
    userStarter: { id: 1, functionId: 1, priv: 255, parameter: 50, entityTypeId: 1, idLineViewId: 128, indexTypeId: 1 },
    pPwd: '',
    loginMessage: "",
    loadMessage: "",
    menu: { id: 0, name: "", menuItems: [] },
    menuHistory: [],
    sideMode: 0,
    mainMode: 1,
    isAdvanced: false,
    isConfig: false,
    isEditable: false,
    attributeConfig: { id: 0 },
    attributeUse: new AttributeUse(),
    lookupsPage: 0,
    graphData: graphics,
    longText: '',
    quarkOutput: '',   // details of the last Quark run (mainMode 4)
    quarkStatus: null, // { message, reports } shown on row 20 after a Quark run
    typeOutput: { cleared: false, segments: [] }, // Quark type output drawn over the view
    typeCursor: { x: 0, y: 3 }, // where the next type output starts; reset when the view refreshes
    quarkWaiting: null, // { kind, resolve } while a procedure waits for a patient (run "SLCT") or on a screen (run "SCRN")
    userName: '',
    nPwd: '',
    isAdmin: false, // may open admin.html (AuthSettings:AdminRoles)
    valueClicked(a, v) {
        if (this.isEditable) {
            this.rowClicked(v.seq)
        }
        else if (a.dataTypeId == 2 || a.dataTypeId == 7) {
            this.graph(a);
        }
        else if (a.dataTypeId == 6) {
            this.showLongText(v)
        }
    },
    showLongText(v) {
        this.getLongText(v)
        this.mainMode = 3;
    },
    // ---------------------------------------------------------------- changing values, a row at a time
    // Change mode (menu function 5 'Change', or a SCRN item flagged 32) shows which rows can be changed;
    // clicking one opens it: its values in the screen's own table become inputs, lookups open a picker.
    // Save sends the row (POST SaveRow) with the values it had when shown, so a row changed or moved in
    // the meantime is refused, not overwritten. Adding a row, or changing its date, renumbers the rows.

    get isDatedView() {
        return (this.view?.dateAttributeId ?? 0) > 0
    },
    // values of this screen's own table that aren't calculated, of a type that can be typed or picked
    isEditableAttribute(a) {
        return this.canEdit && a.tableId != null && a.tableId === this.view.tableId && !a.calculated
            && [1, 2, 3, 4, 6, 7, 8].includes(a.dataTypeId)
    },
    get editableAttributes() {
        return (this.view.viewAttributes ?? []).filter(a => this.isEditableAttribute(a))
    },
    // the rows shown on this page (by Seq), for picking one to change
    get rowSeqs() {
        const seqs = new Set()
        for (const a of this.view.viewAttributes ?? []) {
            if (a.tableId !== this.view.tableId) continue
            for (const v of this.valuesMap[a.attributeId] ?? []) seqs.add(v.seq)
        }
        return [...seqs].sort((x, y) => x - y)
    },
    // the line a row is picked on: its date, else the first of the table's attributes
    get rowLineAttribute() {
        const atts = (this.view.viewAttributes ?? []).filter(a => a.tableId === this.view.tableId)
        return atts.find(a => a.attributeId === this.view.dateAttributeId) ?? atts[0]
    },
    async setEditable() {
        if (this.isEditable || !this.view?.id) return
        if (!this.canEdit) {
            this.quarkStatus = { message: 'You are not allowed to change values', reports: [] }
            return
        }
        if (this.entityId === 0) {
            this.quarkStatus = { message: 'Select a patient first', reports: [] }
            return
        }
        if (this.editableAttributes.length === 0) {
            this.quarkStatus = { message: 'Nothing on this screen can be changed', reports: [] }
            return
        }
        this.quarkStatus = null
        this.isEditable = true
        this.editMenuBackup = this.menu
        this.mainMode = 1
        if (this.isDatedView) {
            this.editMessage = 'Click a row to change it, or New row'
            this.refreshEditMenu()
        } else {
            // a screen without dated rows has one row: open it straight away, with its values as they are now
            this.refreshEditMenu()
            await this.getMainValues(0)
            if (this.isEditable) this.startRowEdit(1)
        }
    },
    // the menu while changing: the row's actions, or (no row open) New row, paging and Finished
    refreshEditMenu() {
        const item = (seq, name, fn) => ({ seq, name, function: fn, nextMenuId: 0, startMenuId: 0 })
        const items = []
        if (this.rowEdit) {
            items.push(item(0, 'Save', 'EDIT_SAVE'), item(1, 'Cancel', 'EDIT_CANCEL'))
            if (this.isDatedView && !this.rowEdit.isNew) items.push(item(2, 'Delete row', 'EDIT_DELETE'))
        } else {
            if (this.isDatedView) items.push(item(0, 'New row', 'EDIT_NEW'), item(3, 'Up screen', '2'), item(4, 'Down screen', '3'))
            items.push(item(2, 'Finished', 'EDIT_DONE'))
        }
        this.menu = { id: -100, name: this.rowEdit ? (this.rowEdit.isNew ? 'NEW ROW' : 'CHANGE ROW') : 'CHANGE', menuItems: items }
    },
    // leaving change mode (another screen, patient or menu): false if the user keeps unsaved changes
    leaveEditing() {
        if (!this.isEditable) return true
        if (this.rowEdit && this.isRowDirty() && !window.confirm('Discard the changes to this row?')) return false
        this.isEditable = false
        this.rowEdit = null
        this.picker = null
        this.editMessage = ''
        if (this.mainMode === 3 && this.longTextEdit) this.mainMode = 1
        this.longTextEdit = null
        if (this.editMenuBackup) this.menu = this.editMenuBackup
        this.editMenuBackup = null
        return true
    },
    finishEditing() {
        if (this.leaveEditing()) this.getMainValues()
    },
    rowClicked(seq) {
        if (this.rowEdit?.seq === seq && !this.rowEdit.isNew) return
        if (this.rowEdit && this.isRowDirty() && !window.confirm('Discard the changes to this row?')) return
        if (this.rowEdit?.isNew) this.getMainValues()   // put back the rows moved down for the new one
        this.startRowEdit(seq)
    },
    // the value as the page showed it (what the server checks has not changed)
    shownText(attributeId, seq) {
        return (this.valuesMap[attributeId] ?? []).find(v => v.seq === seq)?.text ?? ''
    },
    startRowEdit(seq, isNew = false) {
        const draft = {}, original = {}
        for (const a of this.view.viewAttributes ?? []) {
            if (a.tableId !== this.view.tableId || a.calculated) continue
            original[a.attributeId] = isNew ? '' : this.shownText(a.attributeId, seq)
        }
        for (const a of this.editableAttributes) {
            const shown = original[a.attributeId] ?? ''
            // a long text shows as Y: its text is fetched when it is opened
            draft[a.attributeId] = a.dataTypeId === 6 ? { text: null, has: shown === 'Y' }
                : { text: a.dataTypeId === 4 ? this.isoToTyped(shown, a) : shown, lookupId: undefined }
        }
        if (isNew && this.view.dateAttributeId && draft[this.view.dateAttributeId]) {
            const dateAttribute = this.editableAttributes.find(a => a.attributeId === this.view.dateAttributeId)
            draft[this.view.dateAttributeId].text = this.isoToTyped(this.todayIso(), dateAttribute)
        }
        this.picker = null
        this.rowEdit = { seq, isNew, draft, original, errors: {}, saving: false }
        this.editMessage = isNew ? 'New row: type the values, then Save (Enter)' : 'Change the values, then Save (Enter); Esc cancels'
        this.refreshEditMenu()
        setTimeout(() => document.querySelector('.row-edit input:not([readonly])')?.focus(), 0)
    },
    async startNewRow() {
        if (!this.isDatedView) return
        if (this.rowEdit && this.isRowDirty() && !window.confirm('Discard the changes to this row?')) return
        // a new row is the latest, at the top of the first page: the rows shown move down a line
        this.rowEdit = null
        await this.getMainValues(0)
        const moved = {}
        for (const [id, vals] of Object.entries(this.valuesMap)) {
            const a = this.view.viewAttributes.find(x => x.attributeId == id)
            moved[id] = a?.tableId === this.view.tableId
                ? vals.map(v => ({ ...v, seq: v.seq + 1 })).filter(v => v.seq <= this.view.nRows)
                : vals
        }
        this.valuesMap = moved
        this.startRowEdit(1, true)
    },
    cancelRow() {
        const wasNew = this.rowEdit?.isNew
        this.rowEdit = null
        this.picker = null
        if (!this.isDatedView) {
            this.leaveEditing()
            return
        }
        this.editMessage = 'Click a row to change it, or New row'
        this.refreshEditMenu()
        if (wasNew) this.getMainValues()
    },
    isRowDirty() {
        const r = this.rowEdit
        if (!r) return false
        return this.changedValues().length > 0
    },
    // the row's values to send: those changed (all those given, for a new row)
    changedValues() {
        const r = this.rowEdit, values = []
        for (const a of this.editableAttributes) {
            const d = r.draft[a.attributeId]
            if (!d) continue
            if (a.dataTypeId === 6) {
                if (d.text !== null && (d.changed || r.isNew) && (d.text !== '' || d.has))
                    values.push({ attributeId: a.attributeId, text: d.text })
                continue
            }
            const text = (a.dataTypeId === 4 ? this.typedToIso(d.text) ?? d.text : d.text ?? '').trim()
            const before = r.original[a.attributeId] ?? ''
            if (r.isNew ? text !== '' : (text !== before || (d.lookupId !== undefined && text !== '')))
                values.push({ attributeId: a.attributeId, text, lookupId: d.lookupId ?? null })
        }
        return values
    },
    // checks before sending (the server checks everything again); returns the first problem or null
    validateRow() {
        const r = this.rowEdit, errors = {}
        for (const a of this.editableAttributes) {
            const d = r.draft[a.attributeId]
            const text = (d?.text ?? '').trim()
            if (a.dataTypeId === 6 || text === '') {
                if (a.attributeId === this.view.dateAttributeId && this.isDatedView) errors[a.attributeId] = 'the date is required'
                continue
            }
            switch (a.dataTypeId) {
                case 1: if (text.length > 80) errors[a.attributeId] = 'at most 80 characters'; break
                case 2: if (!/^[-+]?(\d+\.?\d*|\.\d+)$/.test(text)) errors[a.attributeId] = 'must be a number'; break
                case 4: if (this.typedToIso(text) === null) errors[a.attributeId] = 'must be a date (dd.mm.yyyy)'; break
                case 8: if (!/^(\d{1,2}):?(\d{2})$/.test(text) && !/^[A-Za-z]+$/.test(text)) errors[a.attributeId] = 'must be a time (hh:mm) or PRE/POST'; break
            }
        }
        r.errors = errors
        const first = Object.entries(errors)[0]
        if (!first) return null
        const a = this.editableAttributes.find(x => x.attributeId == first[0])
        return `${a?.name ?? 'A value'}: ${first[1]}`
    },
    rowValuesForServer(seq) {
        return Object.entries(this.rowEdit.original).map(([id, text]) => ({ attributeId: Number(id), text }))
    },
    async saveRow() {
        const r = this.rowEdit
        if (!r || r.saving) return
        this.picker = null
        const problem = this.validateRow()
        if (problem) {
            this.editMessage = problem
            return
        }
        const values = this.changedValues()
        if (values.length === 0) {
            this.editMessage = 'Nothing has changed'
            this.cancelRow()
            return
        }
        r.saving = true
        this.editMessage = 'Saving..'
        let result
        try {
            result = await fetchWrapper.post('SaveRow', {
                viewId: this.view.id, entityId: this.entityId, seq: r.isNew ? 0 : r.seq,
                values, original: r.isNew ? [] : this.rowValuesForServer(),
            })
        } catch (error) {
            console.error(error)
        }
        r.saving = false
        if (!result) {
            this.editMessage = 'Not saved: the request failed (are you allowed to change values?)'
            return
        }
        if (!result.ok) {
            this.editMessage = result.message
            if (result.conflict) {
                this.rowEdit = null
                this.refreshEditMenu()
                await this.getMainValues()
                this.getNPages()
            }
            return
        }
        await this.afterRowChange(result.seq, result.message)
    },
    async deleteRow() {
        const r = this.rowEdit
        if (!r || r.isNew || !this.isDatedView) return
        const dateText = this.shownText(this.view.dateAttributeId, r.seq)
        if (!window.confirm(`Delete the row${dateText ? ' of ' + this.getFormattedDate(dateText, { displayLength: 10 }) : ''}?\n\n` +
            'This removes the whole row, including any of its values not shown on this screen.')) return
        this.editMessage = 'Deleting..'
        let result
        try {
            result = await fetchWrapper.post('DeleteRow', {
                viewId: this.view.id, entityId: this.entityId, seq: r.seq, original: this.rowValuesForServer(),
            })
        } catch (error) {
            console.error(error)
        }
        if (!result) {
            this.editMessage = 'Not deleted: the request failed'
            return
        }
        if (!result.ok && !result.conflict) {
            this.editMessage = result.message
            return
        }
        await this.afterRowChange(result.ok ? 0 : r.seq, result.message)
    },
    // after a save or delete: show the page the row is now on, briefly highlighted
    async afterRowChange(seq, message) {
        this.rowEdit = null
        this.picker = null
        const page = seq > 0 && this.isDatedView ? Math.floor((seq - 1) / this.view.nRows) : this.page
        await this.getMainValues(page)
        this.getNPages()
        this.getIdValues()   // the ID line may show a changed value
        if (!this.isDatedView) {
            this.leaveEditing()
            this.quarkStatus = { message, reports: [] }
        } else {
            this.editMessage = message
            this.refreshEditMenu()
        }
        this.highlightSeq = seq
        setTimeout(() => { if (this.highlightSeq === seq) this.highlightSeq = 0 }, 2500)
    },
    rowInputKeydown(e) {
        // keys typed into the row's inputs don't reach the screen's keyboard handler (menus, patients)
        e.stopPropagation()
        if (e.key === 'Enter') {
            e.preventDefault()
            this.saveRow()
        } else if (e.key === 'Escape') {
            e.preventDefault()
            this.cancelRow()
        }
    },
    draftChanged(a) {
        if (this.rowEdit?.errors?.[a.attributeId]) delete this.rowEdit.errors[a.attributeId]
    },
    setDraft(a, text) {
        const d = this.rowEdit?.draft[a.attributeId]
        if (!d) return
        d.text = text
        this.draftChanged(a)
    },
    // dates are typed as on screen (dd.mm.yyyy; dd.mm.yy; t for today) and sent as yyyy-mm-dd
    isoToTyped(iso, a) {
        if (!iso || iso.length < 8) return ''
        return this.getFormattedDate(iso, { displayLength: Math.max(a?.displayLength ?? 10, 10) })
    },
    typedToIso(text) {
        text = (text ?? '').trim()
        if (text === '') return ''
        if (/^(t|today)$/i.test(text)) return this.todayIso()
        if (/^\d{4}-\d{2}-\d{2}$/.test(text)) return this.validIso(text)
        const m = /^(\d{1,2})[.\/-](\d{1,2})[.\/-](\d{2}|\d{4})$/.exec(text) ?? /^(\d{2})(\d{2})(\d{2}|\d{4})$/.exec(text)
        if (!m) return null
        let year = Number(m[3])
        if (m[3].length === 2) {
            // two digits: this century unless that would be more than a year ahead
            const now = new Date().getFullYear()
            year += 2000
            if (year > now + 1) year -= 100
        }
        return this.validIso(`${year}-${m[2].padStart(2, '0')}-${m[1].padStart(2, '0')}`)
    },
    validIso(iso) {
        const d = new Date(iso + 'T00:00:00Z')
        return !Number.isNaN(d.getTime()) && d.toISOString().startsWith(iso) ? iso : null
    },
    todayIso() {
        const d = new Date()
        return `${d.getFullYear()}-${String(d.getMonth() + 1).padStart(2, '0')}-${String(d.getDate()).padStart(2, '0')}`
    },
    // long text: the text editor (mainMode 3) changes the row's draft
    async editLongText(a) {
        const d = this.rowEdit?.draft[a.attributeId]
        if (!d) return
        if (d.text === null) {
            d.text = d.has && !this.rowEdit.isNew
                ? (await fetchWrapper.get(`LongText/${this.entityId},${a.attributeId},${this.rowEdit.seq}`))?.text ?? ''
                : ''
        }
        this.longTextEdit = a
        this.longText = d.text
        this.mainMode = 3
    },
    longTextDone(keep) {
        const a = this.longTextEdit
        if (keep && a && this.rowEdit?.draft[a.attributeId]) {
            const d = this.rowEdit.draft[a.attributeId]
            if (d.text !== this.longText) d.changed = true
            d.text = this.longText
        }
        this.longTextEdit = null
        this.mainMode = 1
    },

    // an input's width: the value's width on screen, but room to type a whole date or time
    editWidth(a) {
        const min = a.dataTypeId === 4 ? 10 : a.dataTypeId === 8 ? 5 : a.dataTypeId === 6 ? 6 : 3
        return Math.min(Math.max(a.displayLength || 0, min), 80 - a.x)
    },
    editPlaceholder(a) {
        return a.dataTypeId === 4 ? 'dd.mm.yyyy' : a.dataTypeId === 8 ? 'hh:mm' : ''
    },
    editHint(a) {
        switch (a.dataTypeId) {
            case 2: return ': a number'
            case 4: return ': a date, dd.mm.yyyy or dd.mm.yy (t: today)'
            case 7: return ': a number, optionally starting with < or > (e.g. 42, <10, >5.5)'
            case 8: return ': a time, hh:mm, or PRE / POST'
            default: return ''
        }
    },
    longTextLabel(a) {
        const d = this.rowEdit?.draft[a.attributeId]
        if (!d) return ''
        const has = d.text === null ? d.has : d.text !== ''
        return (has ? 'Edit' : 'Add') + (d.changed ? '*' : '')
    },
    longTextFieldKeydown(e, a) {
        e.stopPropagation()
        if (e.key === 'Enter' || e.key === ' ') { e.preventDefault(); this.editLongText(a) }
        else if (e.key === 'Escape') { e.preventDefault(); this.cancelRow() }
    },
    get pickerHeight() {
        const p = this.picker
        if (!p) return 0
        // a little over the lines, for the border, so a list that fits shows no scrollbar
        return p.kind === 'full' ? 18.8 : p.lines + 0.2
    },

    // ---------------------------------------------------------------- lookup picker
    // Chosen by the attribute's lookups: a few short ones drop down as a plain list beside the value;
    // up to 150 get a search box above the list, sized to the longest; more than that, or long names
    // (diagnosis codes, say), open a search across the screen that asks the server (name or code).
    lookupInfoCache: {},
    async openPicker(a, typed = '') {
        if (!this.rowEdit) return
        let info = this.lookupInfoCache[a.attributeId]
        if (!info) {
            info = await fetchWrapper.get('LookupInfo/' + a.attributeId)
            this.lookupInfoCache[a.attributeId] = info
        }
        const longest = Math.max(info.maxLength ?? 0, 4)
        const kind = info.items && info.count <= 10 && longest <= 30 && !typed ? 'list'
            : info.items && longest <= 40 ? 'search'
            : 'full'
        const line = this.lineOrdinal(a, this.rowEdit.seq)   // the value's line (its baseline)
        const lines = kind === 'list' ? info.count + 1 : kind === 'search' ? Math.min(info.count + 1, 10) + 1 : 0
        let width = Math.min(Math.max(longest + 2, a.displayLength + 1, kind === 'search' ? 24 : 0), 78)
        let x = Math.max(0, Math.min(a.x, 80 - width))
        // below the value if it fits above line 20, otherwise above it
        let y = line + lines <= 20 ? line : Math.max(2, line - 1 - lines)
        if (kind === 'full') { x = 0; y = 1.6; width = 80 }
        const current = this.rowEdit.draft[a.attributeId]?.text ?? ''
        this.picker = {
            attribute: a, kind, info, x, y, width, lines,
            filter: typed, items: info.items ?? [], highlight: 0, loading: false, current,
        }
        if (kind === 'full') this.searchPicker()
        else this.filterPicker()
        setTimeout(() => {
            const el = document.querySelector('.picker input') ?? document.querySelector('.picker')
            el?.focus()
            const i = this.picker?.items.findIndex(l => l.name === current) ?? -1
            if (i >= 0 && !typed) this.movePicker(i + 1 - this.picker.highlight)
        }, 0)
    },
    // the picker's rows: (clear) first, then the matching lookups
    get pickerRows() {
        const p = this.picker
        if (!p) return []
        return [{ id: null, name: '(clear)', code: '' }, ...p.shown ?? []]
    },
    filterPicker() {
        const p = this.picker
        const f = p.filter.trim().toLowerCase()
        p.shown = f === '' ? p.items
            : [...p.items.filter(l => l.name.toLowerCase().startsWith(f)),
               ...p.items.filter(l => !l.name.toLowerCase().startsWith(f)
                   && (l.name.toLowerCase().includes(f) || (l.code ?? '').toLowerCase().startsWith(f)))]
        p.highlight = f === '' ? 0 : Math.min(1, p.shown.length)
    },
    pickerSearchTimer: null,
    // the full-screen picker asks the server, a moment after typing stops
    searchPicker() {
        clearTimeout(this.pickerSearchTimer)
        this.pickerSearchTimer = setTimeout(async () => {
            const p = this.picker
            if (!p || p.kind !== 'full') return
            const term = p.filter.replace(/\//g, ' ').trim()
            p.loading = true
            const items = await fetchWrapper.get(`LookupSearch/${p.attribute.attributeId},200/${encodeURIComponent(term)}`)
            if (this.picker !== p || p.filter.replace(/\//g, ' ').trim() !== term) return
            p.shown = items ?? []
            p.highlight = term === '' ? 0 : Math.min(1, p.shown.length)
            p.loading = false
        }, 250)
    },
    pickerInput(e) {
        this.picker.filter = e.target.value
        if (this.picker.kind === 'full') this.searchPicker()
        else this.filterPicker()
    },
    movePicker(by) {
        const p = this.picker
        if (!p) return
        p.highlight = Math.max(0, Math.min(this.pickerRows.length - 1, p.highlight + by))
        setTimeout(() => document.querySelector('.picker li.highlight')?.scrollIntoView({ block: 'nearest' }), 0)
    },
    pickerKeydown(e) {
        e.stopPropagation()
        const p = this.picker
        if (!p) return
        switch (e.key) {
            case 'ArrowDown': e.preventDefault(); this.movePicker(1); break
            case 'ArrowUp': e.preventDefault(); this.movePicker(-1); break
            case 'PageDown': e.preventDefault(); this.movePicker(10); break
            case 'PageUp': e.preventDefault(); this.movePicker(-10); break
            case 'Enter': e.preventDefault(); this.choosePickerRow(this.pickerRows[p.highlight]); break
            case 'Escape': e.preventDefault(); this.closePicker(); break
            case 'Tab': this.closePicker(); break
            default:
                // the plain list has no search box: a letter jumps to the first lookup starting with it
                if (p.kind === 'list' && e.key.length === 1) {
                    const i = this.pickerRows.findIndex((l, ix) => ix > 0 && l.name.toLowerCase().startsWith(e.key.toLowerCase()))
                    if (i > 0) this.movePicker(i - p.highlight)
                }
        }
    },
    choosePickerRow(item) {
        const p = this.picker
        if (!p || !item) return
        const d = this.rowEdit.draft[p.attribute.attributeId]
        d.text = item.id === null ? '' : item.name
        d.lookupId = item.id
        this.draftChanged(p.attribute)
        this.closePicker()
    },
    closePicker() {
        const a = this.picker?.attribute
        this.picker = null
        if (a) setTimeout(() => document.getElementById('edit-' + a.attributeId)?.focus(), 0)
    },
    // the lookup's field: Enter, Space, Down or a click opens the picker; typing opens it searching
    lookupFieldKeydown(e, a) {
        e.stopPropagation()
        if (e.key === 'Enter' && e.ctrlKey) { e.preventDefault(); this.saveRow(); return }
        if (e.key === 'Enter' || e.key === ' ' || e.key === 'ArrowDown' || e.key === 'F4') {
            e.preventDefault()
            this.openPicker(a)
        } else if (e.key === 'Escape') {
            e.preventDefault()
            this.cancelRow()
        } else if (e.key === 'Delete' || e.key === 'Backspace') {
            e.preventDefault()
            this.choosePickerRowFor(a, { id: null, name: '' })
        } else if (e.key.length === 1 && !e.ctrlKey && !e.altKey && !e.metaKey) {
            e.preventDefault()
            this.openPicker(a, e.key)
        }
    },
    choosePickerRowFor(a, item) {
        const d = this.rowEdit?.draft[a.attributeId]
        if (!d) return
        d.text = item.id === null ? '' : item.name
        d.lookupId = item.id
    },
    nextLookups() {
        this.lookupsPage++
        this.getLookups(this.attribute.id, this.lookupsPage, 20)

    },
    previousLookups() {
        this.lookupsPage--
        this.getLookups(this.attribute.id, this.lookupsPage, 20)
    },
    get viewStart() {
        return this.viewsPage * 19
    },
    get viewEnd() {
        return this.viewStart + 19;
    },
    // methods
    logout() {
        if (!this.leaveEditing()) return
        this.canEdit = false;
        this.loginMessage = "";
        this.userStarter = null;
        this.isAdmin = false;
        this.menuHistory = [];
        this.sideMode = 0;
        this.nPwd = "";
    },
    tryLogin() {
        let pwd = this.pPwd
        if (pwd.length == 0) {
            this.authenticated = false;
            this.loginMessage = "You must enter a password";
            return;
        }
        this.loginMessage = 'Checking password..'
        fetchWrapper
            .post('login', { pPwd: pwd, nPwd: this.nPwd, userName: this.userName })
            .then((data) => {
                if (data == null) {
                    this.loginMessage = 'Invalid password'
                } else if (!data.isAuthenticated) {
                    this.loginMessage = data.message;
                } else {
                    this.loginMessage = data.message;
                    this.userStarter = data.userStarter
                    this.isAdmin = data.isAdmin
                    this.canEdit = !!data.canEdit
                    
                    this.getEntityTypes();
                    resetLoginTimer()
                }
            })
            .catch((error) => console.error(error));

        this.pPwd = '';

    },
    async init() {
        // the single-file demo (DemoBuilder Output=Html) answers requests in the page: no Windows login
        if (window.photonApi) {
            const data = await window.photonApi.get('user');
            this.userName = data.userName;
            this.requireNetworkLogin = data.requireNetworkLogin;
            this.loginMessage = data.loginMessage ?? '';
            // its admin page (over this one) changed the metadata
            window.addEventListener('photon-metadata-changed', () => this.reloadMetadata());
            return;
        }

        const response = await fetch(BASE_URL + 'user', {
            method: 'GET',
            headers: {
                'Content-Type': 'application/json'
            }
        });
        if (response.ok) {
            const data = await response.json();
            this.userName = data.userName;
            this.requireNetworkLogin = data.requireNetworkLogin;
        } else {
            console.error('Failed to fetch user:', response.status);
        }
    },
    getFormattedDate(date, a) {
        //console.log(JSON.stringify(date));
        date = date ?? '';
        if (date.length < 8) return '';

        let [year, month, day] = date.split('-');
        if (a.displayLength < 10) {
            year = year.substring(2, 4)
        }
        return `${day}.${month}.${year}` ?? '';
    },
    // time arrives as 'hh:mm'; shown as 'hh:mm' if the field is wide enough, otherwise 'hhmm'.
    // Anything else (e.g. 'PRE', 'POST') is shown as it is.
    getFormattedTime(time, a) {
        time = time ?? '';
        if (!/^\d{2}:\d{2}$/.test(time)) return time;

        return a.displayLength > 4 ? time : time.replace(':', '');
    },
    // the metadata changed: screens, menus and the start menu again, staying on the same patient, screen
    // and page where they still exist (a row being changed stays open on the screen it was opened on)
    async reloadMetadata() {
        if (!this.userStarter) return
        const types = await fetchWrapper.get('EntityTypes')
        this.entityTypes = types
        const entityType = types.find(t => t.id == this.entityType?.id) ?? types.find(t => t.id == this.userStarter.entityTypeId)
        if (!entityType) return
        this.entityType = entityType
        this.views = entityType.views
        this.userStarter.menu = await fetchWrapper.get('Menu/' + this.userStarter.menu.id)
        if (!this.isEditable && this.menu?.id > 0) this.menu = await fetchWrapper.get('Menu/' + this.menu.id)
        if (this.rowEdit) return
        const view = entityType.views.find(v => v.id == this.view?.id)
        if (!view) return
        this.view = view
        if (this.entityId > 0) {
            this.getIdValues()
            this.getMainValues(this.page)
            this.getNPages()
        }
    },
    getEntityTypes() {
        fetchWrapper
            .get('EntityTypes')
            .then(data => {
                this.entityTypes = data
                this.setEntityType(this.entityTypes.find(e => e.id == this.userStarter.entityTypeId))
                this.goHome()

            })
            .catch((error) => console.log('error1' + error));
    },
    async getLookups(attributeId, page, rows) {
        return await fetchWrapper
            .get('Lookups/' + attributeId + ',' + page + ',' + rows)
            .then(data => {
                this.lookups = data
            })
            .catch((error) => {
                console.log('error1' + error)
                this.lookups = [];
            });
    },
    setEntityType(entityType) {
        if (entityType !== this.entityType) {
            this.entityType = entityType
            this.setIndexType(this.entityType.indexTypes.find(t => t.id == this.entityType.defaultIndexTypeId))
            this.viewsPage = 0;
            this.indexesPage = 0;
            this.indexTypePage = 0;
            this.viewSearch = '';
            this.indexSearch = '';
            this.lookupSearch = '';
            this.clear()
            this.sideMode = 1
            this.getIndexes()
            this.getViews()
        }
    },
    setIndexType(indexType) {
        this.indexType = indexType
    },
    async getIndexes() {
        if (this.indexSearch?.length >= 1 || typeof this.indexSearch === 'number') {
            await fetchWrapper
                .get('Indexes/' + this.indexType.id + ',' + this.indexesPage + ',19' + '/' + this.indexSearch)
                .then((data) => {
                    this.indexes = data
                })
                .catch((error) => console.error(error));
            if (indexTimer) {
                clearTimeout(indexTimer)
            }
            indexTimer = setTimeout(() => {
                this.indexesPage = 0;
                this.indexSearch = ''
                this.indexes = []
            }, 100000);

        } else this.indexes = []
    },
    async nextIndex() {
        let index = this.indexes.find(i => i.entityId == this.entityId)
        let ix = this.indexes.indexOf(index)

        if (ix < this.indexes.length - 1) {
            let newIndex = this.indexes[ix + 1]
            this.setEntity(newIndex.entityId)
        } else if (ix == 18) {
            await this.getIndexNextPage()
            if (this.indexes.some(Boolean)) {
                this.setEntity(this.indexes[0].entityId)
            }
        }
    },
    async previousIndex() {
        let index = this.indexes.find(i => i.entityId == this.entityId)
        let ix = this.indexes.indexOf(index)

        if (ix > 0) {
            let newIndex = this.indexes[ix - 1]
            this.setEntity(newIndex.entityId)
        } else {
            await this.getIndexPreviousPage()
            if (this.indexes.some(Boolean)) {
                this.setEntity(this.indexes[this.indexes.length - 1].entityId)
            }
        }
    },
    async getIndexNextPage() {
        this.indexesPage++
        await this.getIndexes();
    },
    async getIndexPreviousPage() {
        this.indexesPage--
        await this.getIndexes();
    },
    nextPage() {
        if (this.page < this.nPages - 1) {
            this.getMainValues(this.page + 1)
        }
    },
    previousPage() {
        if (this.page > 0) {
            this.getMainValues(this.page - 1)
        }
    },
    showConfig(a) {
        this.sideMode = 5
        this.getAttributeConfig(a.attributeId)
        this.getAttributeUse(a.attributeId)
    },
    graph(a) {
        if (this.entityId > 0 && (a.dataTypeId == 2 || a.dataTypeId == 7)) {
            this.graphData.zoomFraction=1
            fetchWrapper
                .get('DatedValues/' + this.entityId + ',' + a.attributeId)
                .then((data) => {
                    this.graphData.datedValues = data
                    this.graphData.plot()
                    this.attribute = a
                    this.mainMode = 2;
                })
                .catch((error) => console.error(error));
        }
    },
    graphZoom(dir) {
        if (this.graphData && this.mainMode == 2) {
            let zf = this.graphData.zoomFraction
            if (dir > 0 && zf <= 0.5) {
                zf = zf * 2.0
            }
            else if (dir < 0 && this.graphData.datedValues?.length * zf >= 4) {
                zf = zf / 2.0
            }
            this.graphData.zoomFraction = zf
            this.graphData.plot()
        }
    },
    async getAttributeConfig(attributeId) {
        this.loadMessage = "loading.."
        fetchWrapper
            .get('AttributeConfig/' + attributeId)
            .then((data) => {
                this.attributeConfig = data
                this.lookupsPage = 0
                this.loadMessage = null
            })
            .catch((error) => console.error(error));
    },

    async getAttributeUse(attributeId) {
        this.attributeUse = new AttributeUse()
        fetchWrapper
            .get('AttributeUse/' + attributeId)
            .then((data) => {
                this.attributeUse = data
                this.loadMessage = null
            })
            .catch((error) => console.error(error));
    },
    // page is only changed once its values arrive: rows are positioned from this.page (lineOrdinal),
    // so changing it first redraws the old values a page out of place until the fetch completes
    async getMainValues(page = this.page) {
        try {

            this.clearTypeOutput();
            const request = ++mainValuesRequest;
            const url = `ViewValues/${this.view.id},${this.entityId},${page}`;

            const vals = await fetchWrapper.get(url) || [];
            if (request !== mainValuesRequest) return; // a later request superseded this one

            //petite-vue can't handle a Map, but this works.
            //object with properties named by attributeId and consisting of the array of values for that attribute
            //{"1234":[{attributeId: 1234, seq: 1, text: "hi"}, {attributeId:1234, seq: 2, text:"lo"}], "1235":[...], ... }
            this.valuesMap = Object.groupBy(vals, v => v.attributeId);            
            //get the array of values using bracket notation: this.valuesMap[attributeId]

            // set page AFTER valuesMap. petite-vue's scheduler drops a job that is re-triggered after it has
            // already run in the same flush: setting page first runs the row-position (:y) updates with the old
            // rows, then the v-for swaps in the new rows and their repositioning is dropped (rows left misplaced).
            this.page = page;

        } catch (error) {
            console.error("Error fetching or mapping data:", error);
        }
    },
    async getLongText(v) {
        fetchWrapper
            .get(`LongText/${this.entityId},${v.attributeId},${v.seq}`)
            .then(data => {
                this.longText = data?.text;
            })
    },
    lineOrdinal(a, seq) {
        return (a.y + seq - this.view.nRows * this.page - 1)
    },
    async getIdValues() {
        fetchWrapper
            .get('IdValues/' + this.entityId)
            .then((data) => this.idValues = data)
            .catch((error) => console.error(error));
    },
    getViews() {
        let search = this.viewSearch
        this.viewsPage = 0;
        this.menuHistory = []

        if (search?.length > 0) {
            this.views = this.entityType.views.filter(v => v.captions.some(c => c.text.toLowerCase().includes(search.toLowerCase())));

            return;
        }
        this.views = this.entityType.views;

    },
    indexSearchChanged() {
        //debounce
        let timer = setTimeout(() => {
            this.indexesPage = 0;
            this.getIndexes();
        }, 500);
    },
    setView(view) {
        if (!this.leaveEditing()) return
        this.view = view
        this.mainMode = 1;
        this.page = 0
        this.clearTypeOutput()
   
        if (this.entityId > 0) {
            this.getMainValues();
            this.getNPages();
        }
    },

    setEntity(entityId) {
        // changing one patient's values: another patient ends that (if the changes may be dropped)
        if (entityId !== this.entityId && !this.leaveEditing()) return
        // a running procedure is waiting for a patient (run "SLCT"): this is the answer
        if (this.quarkWaiting?.kind === 'patient') this.quarkWaiting.resolve(entityId)
        this.entityId = entityId
        this.page = 0
        if (indexTimer) {
            clearTimeout(indexTimer)
        }
        indexTimer = setTimeout(() => {
            this.indexesPage = 0;
            this.indexes = []
            this.indexSearch = ''

        }, 10000);


        if (this.entityId > 0) {
            this.getIdValues()
            if (this.view.id > 0) {
                if (this.mainMode == 2 && this.attribute) {
                    this.graph(this.attribute)
                } else {
                    this.getMainValues()
                    this.getNPages()
                }
                return
            }
        }
    },
    getNPages() {
        fetchWrapper
            .get('NPages/' + this.view.id + ',' + this.entityId)
            .then((data) => this.nPages = data)
            .catch((error) => console.error(error));
    },
    getMenu(id) {
        if (id != this.menu.id) {

            if (id < 0) {
                if (this.menuHistory.some(Boolean)) {
                    this.menu = this.menuHistory.pop()
                } else {
                    this.goHome()
                }
                return
            }

            let lastMenu = this.menuHistory.some(Boolean) ? this.menuHistory[this.menuHistory.length - 1] : null;

            if (lastMenu == null ||
                lastMenu.id !== this.menu.id
            ) {
                this.menuHistory.push(this.menu)
            }

            fetchWrapper
                .get('Menu/' + id)
                .then((data) => {
                    if (data.menuItems?.length === 0) {
                        data.menuItems.push({ "name": "Prev. menu", "function": "", "seq": 3, "nextMenuId": -2, "startMenuId": 0 })
                        if (this.view.dateAttributeId > 0) {
                            data.menuItems.push({ "name": "Up screen", "function": "2", "seq": 1, "nextMenuId": 0, "startMenuId": 0 })
                            data.menuItems.push({ "name": "Down screen", "function": "3", "seq": 2, "nextMenuId": 0, "startMenuId": 0 })
                        }
                    }
                    // changing values (e.g. a SCRN item flagged for change): this is the menu to go back to
                    if (this.isEditable) this.editMenuBackup = data
                    else this.menu = data
                })
                .catch((error) => console.error(error));
        }
    },
    goHome() {
        if (!this.leaveEditing()) return
        this.menu = this.userStarter.menu;
        this.menuHistory = []
        this.setEntityType(this.entityTypes.find(t => t.id == this.userStarter.entityTypeId))
        this.setIndexType(this.entityType.indexTypes.find(t => t.id == this.userStarter.indexTypeId))
        this.sideMode = 1
        this.viewSearch = ""
        this.isAdvanced = false
        this.isConfig = false
        this.isEditable = false
        this.mainMode = 1;
        this.clear
    },
    doMenuItem(item) {
        item.isSelected = true
        let timer = setTimeout(() => {
            item.isSelected = false
        }, 500);
        // the menu while changing values (refreshEditMenu)
        switch (item.function) {
            case 'EDIT_SAVE': this.saveRow(); return
            case 'EDIT_CANCEL': this.cancelRow(); return
            case 'EDIT_DELETE': this.deleteRow(); return
            case 'EDIT_NEW': this.startNewRow(); return
            case 'EDIT_DONE': this.finishEditing(); return
        }
        let changeAfter = false
        switch (item.function) {
            case 'SCRN':
                this.setView(this.entityType.views.find(v => v.id == item.parameter1))
                // flagged 32: the screen opens for changing values
                changeAfter = (item.flags & 32) === 32
                break;
            case 'CHGE':
                this.setEntityType(this.entityTypes.find(e => e.id == item.parameter1))
                break;
            case '1':
                let page = window.prompt('go to page:')
                if (page > 0 && page <= this.nPages) {
                    this.getMainValues(page - 1)
                }
                break;

            case '2':
                this.previousPage()
                break;

            case '3':
                this.nextPage()
                break;

            case '5':
                // Change: the menu changes to the editing one, so don't go on to another menu
                this.setEditable();
                return;

            case '6':
                if (this.rowEdit) this.saveRow()
                else if (this.isEditable) this.finishEditing()
                break;

            case 'RUNT':
            case 'RUNQ':
                // Parameter1 is the procedure (0: ask for it); Parameter2-4 are its p2-p4
                this.runQuark(item.parameter1, [item.parameter2, item.parameter3, item.parameter4],
                    item.function === 'RUNQ' && item.parameter3 == 1)   // RUNQ with Parameter3 = 1: Compile
                break;
            default:
            // code block
        }
        if (item.nextMenuId !== 0) {
            this.getMenu(item.nextMenuId)
        } else if (item.startMenuId !== 0) {
            this.getMenu(item.startMenuId)
        }
        // after the menu: change mode keeps the item's menu to go back to when finished
        if (changeAfter) this.setEditable()
    },
    // type output stays on the view until it refreshes; the next type then starts again at 0,3
    clearTypeOutput() {
        this.typeOutput = { cleared: false, segments: [] }
        this.typeCursor = { x: 0, y: 3 }
        if (!this.quarkWaiting) this.quarkStatus = null
    },
    // Runs a Quark procedure for the current entity. Menu items without a procedure Id in
    // parameter1 (Run, Compile, Interpret) ask for it; a negative Id is a user procedure.
    // type output is drawn over the view, continuing from the last type output; each report
    // comes back as text that opens in its own window.
    runQuark(procedureId, parameters = [], compileOnly = false) {
        let id = Number(procedureId) || 0
        if (id === 0) {
            const input = window.prompt('Procedure number:')
            if (input === null) return
            id = Number.parseInt(input.trim(), 10)
            if (!Number.isInteger(id) || id === 0) {
                this.quarkStatus = { message: `"${input}" is not a procedure number`, reports: [] }
                return
            }
        }
        this.mainMode = 1
        this.quarkWaiting?.resolve(null)   // a procedure still waiting (on a screen, for a patient) is stopped
        this.runQuarkWithAnswers(id, parameters, compileOnly)
    },
    // The server stops a run at the first prompt()/yes() it has no answer for and returns the question
    // with the screen output so far. Each question is asked with a browser dialog and the procedure is
    // run again from the start with all the answers so far (runs write nothing, so each replay reaches
    // the same point). Output is always applied to the screen as it was before the run started.
    async runQuarkWithAnswers(id, parameters = [], compileOnly = false) {
        const [p2, p3, p4] = parameters.map(p => Number(p) || 0)
        let before = { output: this.typeOutput, cursor: this.typeCursor }
        const answers = []
        // replays always start from the entity the run started with; a patient selected during the
        // run (run "SLCT") is one of the answers, so the replay selects it again at the same point
        const entityId = this.entityId || 0
        // uno: a unique session number for the run, the same for every replay
        const sessionNumber = 10000 + Math.floor(Math.random() * 90000)
        const name = `Procedure ${Math.abs(id)}`
        this.quarkStatus = { message: `Running ${name.toLowerCase()}..`, reports: [] }

        while (true) {
            let r
            try {
                r = await fetchWrapper.post('RunQuark', {
                    procedureId: id, entityId, p2: p2 ?? 0, p3: p3 ?? 0, p4: p4 ?? 0, compileOnly, sessionNumber,
                    x: before.cursor.x, y: before.cursor.y, answers
                })
            } catch (error) {
                console.error(error)
            }
            if (!r) {
                this.quarkStatus = { message: `${name}: request failed`, reports: [] }
                return
            }

            // run "SCRN": show the screen first. Showing a new view refreshes it, which clears what was on
            // screen before the run; the run's own output (typed before the SCRN) is then drawn on top
            if (r.view && this.showQuarkScreen(r.view)) {
                before = { output: { cleared: false, segments: [] }, cursor: before.cursor }
            }
            const screen = r.screen ?? { cleared: false, segments: [], x: before.cursor.x, y: before.cursor.y }
            this.typeOutput = screen.cleared ? { cleared: true, segments: screen.segments }
                : { cleared: before.output.cleared, segments: [...before.output.segments, ...screen.segments] }
            this.typeCursor = { x: screen.x, y: screen.y }

            if (r.input?.kind === 'screen') {
                // the procedure waits while the user is on the screen; Continue runs the rest of it
                this.quarkStatus = { message: `${name} is waiting`, reports: [], continue: true, cancel: true }
                const go = await new Promise(resolve => { this.quarkWaiting = { kind: 'screen', resolve } })
                this.quarkWaiting = null
                if (go === null) {
                    this.quarkStatus = { message: `${name}: stopped`, reports: [] }
                    return
                }
                answers.push('shown')
                this.quarkStatus = { message: `Running ${name.toLowerCase()}..`, reports: [] }
                continue
            }

            if (r.input?.kind === 'patient') {
                // run "SLCT": the user picks a patient from the search panel (setEntity answers), or cancels
                this.sideMode = 1
                this.quarkStatus = { message: 'Select a patient from the list', reports: [], cancel: true }
                setTimeout(() => document.getElementById('#searchEntity')?.focus(), 0)
                const picked = await new Promise(resolve => { this.quarkWaiting = { kind: 'patient', resolve } })
                this.quarkWaiting = null
                if (picked === null) {
                    this.quarkStatus = { message: `${name}: no patient selected`, reports: [] }
                    return
                }
                answers.push(String(picked))
                // selecting a patient refreshes the view, so the procedure's output starts afresh
                before = { output: { cleared: false, segments: [] }, cursor: { x: 0, y: 3 } }
                this.quarkStatus = { message: `Running ${name.toLowerCase()}..`, reports: [] }
                continue
            }

            if (r.input) {
                // let the page draw what the procedure typed before the question, then ask it
                this.quarkStatus = { message: r.input.question, reports: [] }
                await new Promise(resolve => requestAnimationFrame(() => setTimeout(resolve, 0)))
                if (r.input.kind === 'yes') {
                    answers.push(window.confirm(r.input.question || 'Yes?') ? 'Y' : 'N')
                } else {
                    const answer = window.prompt(r.input.question || 'Enter a value:', '')
                    if (answer === null) {
                        this.quarkStatus = { message: `${name}: cancelled`, reports: [] }
                        return
                    }
                    answers.push(answer)
                }
                this.quarkStatus = { message: `Running ${name.toLowerCase()}..`, reports: [] }
                continue
            }

            const lines = [`${name}: ${r.ok ? 'finished' : 'failed'}`]
            if (answers.length) lines.push('', 'Answers:', ...answers.map((a, i) => `${i + 1}. ${a}`))
            if (r.exitMessage) lines.push('', r.exitMessage)
            if (r.error) lines.push('', r.error)
            if (r.reports?.length) lines.push('', `Reports: ${r.reports.length}`)
            if (r.warnings?.length) lines.push('', 'Warnings:', ...r.warnings)
            this.quarkOutput = lines.join('\n')

            this.quarkStatus = {
                message: r.error ?? r.exitMessage ?? '',
                reports: r.reports ?? [],
                details: !r.ok || r.warnings?.length > 0,
            }
            return
        }
    },
    // run "SCRN" p1=view st=menu: display that view for the procedure's current entity, with the menu.
    // Returns true if the view was (re)loaded, which clears what was on screen.
    showQuarkScreen(s) {
        let entityChanged = false
        if (s.entityId > 0 && s.entityId !== this.entityId) {
            this.entityId = s.entityId
            this.page = 0
            this.getIdValues()
            entityChanged = true
        }
        const view = this.entityType.views?.find(v => v.id == s.viewId)
            ?? this.entityTypes.flatMap(t => t.views ?? []).find(v => v.id == s.viewId)
        let refreshed = false
        if (!view) {
            console.warn(`run "SCRN": view ${s.viewId} not found`)
        } else if (entityChanged || this.view?.id !== view.id) {
            this.setView(view)
            refreshed = true
        }
        if (s.menuId > 0) this.getMenu(s.menuId)
        return refreshed
    },
    // the status line after a Quark run: the exit/error message, then links to each report and to the details
    get quarkStatusItems() {
        const s = this.quarkStatus
        if (!s) return []
        const message = (s.message ?? '').substring(0, 60)
        const items = [{ x: 1, text: message, kind: 'message' }]
        let x = message.length > 0 ? message.length + 3 : 1
        for (const r of s.reports ?? []) {
            const text = `[${this.reportName(r)}]`
            items.push({ x, text, kind: 'report', report: r })
            x += text.length + 1
        }
        if (s.details) items.push({ x, text: '[Details]', kind: 'details' })
        if (s.continue) {
            items.push({ x, text: '[Continue]', kind: 'continue' })
            x += '[Continue] '.length
        }
        if (s.cancel) items.push({ x, text: '[Cancel]', kind: 'cancel' })
        return items.filter(i => i.text.length > 0)
    },
    quarkStatusClicked(item) {
        if (item.kind === 'report') this.openReport(item.report)
        else if (item.kind === 'details') this.mainMode = 4
        else if (item.kind === 'continue') this.quarkWaiting?.resolve(true)
        else if (item.kind === 'cancel') this.quarkWaiting?.resolve(null)
    },
    reportName(r) {
        return r.file || r.title || `Report ${r.channel}`
    },
    // Opens a report in a new window, where it can be read, printed or saved as a text file
    openReport(r) {
        const esc = s => (s ?? '').replace(/[&<>"']/g,
            c => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' })[c])
        const name = this.reportName(r)
        const fileName = /\.\w+$/.test(name) ? name : name + '.txt'
        const textUrl = URL.createObjectURL(new Blob([r.text], { type: 'text/plain' }))
        const html = `<!doctype html><html><head><meta charset="utf-8"><title>${esc(name)}</title>
<style>
  body { margin: 1em; font-family: Fira Code, Consolas, monospace; }
  pre { font-family: inherit; font-size: 10pt; white-space: pre; }
  .bar { margin-bottom: 1em; font-family: system-ui, sans-serif; }
  .bar a, .bar button { margin-right: 1em; }
  @media print { .bar { display: none; } }
</style></head><body>
<div class="bar"><button onclick="window.print()">Print</button><a href="${textUrl}" download="${esc(fileName)}">Save as ${esc(fileName)}</a></div>
<pre>${esc(r.text)}</pre></body></html>`
        const url = URL.createObjectURL(new Blob([html], { type: 'text/html' }))
        window.open(url, '_blank')
    },
    setAdvanced() {
        if (!this.isAdvanced && this.leaveEditing()) {
            this.isAdvanced = true
            this.menu = JSON.parse('{ "id":0, "name":"ADVANCED", "menuItems":[]}')
            this.sideMode = 2
            this.getViews()
            if (this.view.dateAttributeId > 0) {
                this.menu.menuItems.push({ "name": "Up screen", "function": "2", "seq": 1, "nextMenuId": 0, "startMenuId": 0 })
                this.menu.menuItems.push({ "name": "Down screen", "function": "3", "seq": 3, "nextMenuId": 0, "startMenuId": 0 })
            }
            // any screen with values the user may change (AuthSettings:EditRoles)
            if (this.view?.id && this.canEdit && this.editableAttributes.length > 0) {
                this.menu.menuItems.push({ "name": "Change", "function": "5", "seq": 2, "nextMenuId": 0, "startMenuId": 0 })
            }
        }
    },
    clear() {
        this.view = {}
        this.idValues = []
    },
    keydown(e) {
        // changing values: Escape backs out a step (picker, row, change mode) instead of logging out,
        // Enter saves the row, and the arrows don't move to another patient
        if (this.isEditable) {
            switch (e.key) {
                case "Escape":
                    if (this.picker) this.closePicker()
                    else if (this.mainMode === 3 && this.longTextEdit) this.longTextDone(false)
                    else if (this.rowEdit) this.cancelRow()
                    else this.finishEditing()
                    return
                case "Enter":
                    if (this.rowEdit && !this.picker && this.mainMode === 1) this.saveRow()
                    return
                case "PageUp":
                    if (!this.rowEdit) this.previousPage()
                    return
                case "PageDown":
                    if (!this.rowEdit) this.nextPage()
                    return
                case "ArrowUp":
                case "ArrowDown":
                    return
            }
        }
        switch (e.key) {
            case "Escape":
                this.logout()
                break
            case "ArrowUp":
                this.previousIndex()
                return;
            case "ArrowDown":
                this.nextIndex()
                return;
            case "PageUp":
                this.previousPage()
                return;
            case "PageDown":
                this.nextPage()
                return;
            case "Enter":
                if (this.sideMode > 1) this.goHome()
                return;
            case "HOME":
                this.goHome()
                return
            case "0":
                if (this.sideMode != 1 && !this.isEditable) {
                    let timer = setTimeout(() => {
                        document.getElementById("#searchEntity").focus();
                    }, 500);
                    this.sideMode = 1
                }
                return
            default:
        }
        if (!this.isAdvanced && !this.isEditable) {
            if (Number.isNaN(e.key)) return
            let keyMap = [6, 7, 8, 3, 4, 5, 0, 1, 2]
            let menuId = keyMap[e.key - 1]
            if (menuId === undefined) return
            let menuItem = this.menu.menuItems.find(i => i.seq == menuId)
            if (menuItem === undefined) {
                return;
            }
            if (menuItem !== null) {

                //document.getElementById("#searchEntity").blur();
                this.doMenuItem(menuItem)
            }
        }
    },
    // Caption markup for v-html: the caption text is HTML-escaped, and matches of the view
    // search are wrapped in <tspan> to highlight them. The search is matched literally,
    // so characters such as ( [ . * are not treated as regular-expression syntax.
    viewCaption(text) {
        text = text ?? ''
        const escapeHtml = s => s.replace(/[&<>"']/g,
            c => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' })[c])

        if (!(this.viewSearch?.length > 0)) return escapeHtml(text)

        const reg = new RegExp(this.viewSearch.replace(/[.*+?^${}()|[\]\\]/g, '\\$&'), 'gi')
        let html = ''
        let last = 0
        for (const m of text.matchAll(reg)) {
            html += escapeHtml(text.slice(last, m.index)) + '<tspan>' + escapeHtml(m[0]) + '</tspan>'
            last = m.index + m[0].length
        }
        return html + escapeHtml(text.slice(last))
    }

})


createApp({ app }).mount()

var indexTimer
var loginTimer

function resetLoginTimer() {

    if (loginTimer) {
        clearTimeout(loginTimer)
    }
    loginTimer = setTimeout(() => {
        app.logout()
        location.reload();
    }, 900000);
}

class FetchWrapper {
    constructor(baseUrl) {
        this.baseUrl = baseUrl;
    }

    async get(url) {
        resetLoginTimer()
        if (window.photonApi) return window.photonApi.get(url)   // single-file demo
        const response = await fetch(`${this.baseUrl}${url}`,
            {
                method: 'GET',
                credentials: 'include', // Required to send cookies and Windows/Negotiate auth
                headers: {
                    'Accept': 'application/json'
                }
            });
        this.status = response.status;
        if (!response.ok) {
            console.log(url);
            throw new Error("Network response was not ok");
        }
        return response.json();

    }

    async post(url, data) {
        if (window.photonApi) {   // single-file demo
            resetLoginTimer()
            return window.photonApi.post(url, data)
        }
        const response = await fetch(`${this.baseUrl}${url}`, {
            method: 'POST',
            body: JSON.stringify(data),
            headers: { 'Accept': 'application/json', 'Content-Type': 'application/json' },
            credentials: 'include'
        });
        if (!response.ok) {
            console.log(response.status);
            return;
        }
        resetLoginTimer()
        return response.json();
    }
}
const BASE_URL = new URL('.', window.location.href).href;

const fetchWrapper = new FetchWrapper(BASE_URL);

function AttributeUse() {
    this.nEntities = "..."
    this.perEntity = "..."
    this.latest = "..."
}
function CustomInput(initialLabel, initialPlaceholder = '') {
    return {
        label: initialLabel,
        placeholder: initialPlaceholder,
        text: '',
    }
}


