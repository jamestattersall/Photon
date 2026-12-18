import { createApp, reactive } from './petite-vue.js?module' // 'https://unpkg.com/petite-vue?module'
import { graphics } from './graphics.js'



let mainValuesRequest = 0 // latest ViewValues request; older responses are ignored

const app = reactive({
    charWidth: 12, // number of arbitary screen units in one monotype character width
    fontSize: 20,  // a.k.a font height = charWidth * 5/3 for monotype font
    lineHeight: 24, // space between lines = charWidth * 2 on a DEC VT-100
    editingValue: null,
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
            this.edit(a, v)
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
    async edit(a, v) {
        var vm = this;
        var dl = a.dataTypeId === 4 ? a.displayLength + 5 : a.displayLength;

        var ac = {
            id: a.attributeId,
            x: a.x,
            dataTypeId: a.dataTypeId,
            displayLength: dl
        }

        if (a.dataTypeId == 3) {
            await vm.getLookups(a.attributeId, 0, 12)
            let ll = this.lookups.length 
            let lo = vm.lineOrdinal(a, v.seq) - 1
            ac.height = (ll > 10) ? 10 : ll
            ac.y = lo
            if (ac.height + ac.y > 21) {
                ac.y = 21 - ac.height
            }
        } else {
            ac.y = vm.lineOrdinal(a, v.seq) - 1
            ac.height = 1
        }

        this.attribute = ac;
        this.editingValue = v;
    },
    nextLookups() {
        this.lookupsPage++
        this.getLookups(this.attribute.id, this.lookupsPage, 20)

    },
    previousLookups() {
        this.lookupsPage--
        this.getLookups(this.attribute.id, this.lookupsPage, 20)
    },
    lookupClicked(lookup) {
        let nm = lookup.name.substring(0, this.attribute.displayLength)
        this.value.text = nm;
        this.value.lookupId = lookup.id;
    },
    get viewStart() {
        return this.viewsPage * 19
    },
    get viewEnd() {
        return this.viewStart + 19;
    },
    // methods
    logout() {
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
    handleCompositeInput(e, v) {
        let raw = e.target.value;

        raw = raw.replace(/[^<>0-9.]/g, '');

        // 2. Ensure < or > can only appear at the very beginning
        raw = raw.replace(/(?!^)[<>]/g, '');

        raw = raw.replace(/^([<>])[<>]+/g, '$1');

        raw = raw.replace(/(?<=\d)[^\d.]+/g, '');

        raw = raw.replace(/(?<=\..*)\.$/, '')
        v = raw;
        e.target.value = raw;
    },
    handleCompositeTime(e) {
        if (!this.editingValue) return

        const value = e.target.value;
        // 1. Regex for progressive matching (allows building 'PRE', 'POST', or 'hh:mm')
        // Supports typing 'P' -> 'PR' -> 'PRE', or '1' -> '12' -> '12:' -> '12:3' -> '12:34'
        const progressiveRegex = /^(?:P(?:R(?:E)?)?|P(?:O(?:S(?:T)?)?)?|(?:[01]\d?|2[0-3]?)(?::[0-5]?\d?)?)$/;

        // 2. If empty, or if it matches the allowed progressive pattern, accept it
        if (value === '' || progressiveRegex.test(value)) {
            this.editingValue.text = value;
        } else {
            // 3. Reject the change: force the input element back to the last valid state
            e.target.value = this.editingValue.text;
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

            this.editingValue = null;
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

            this.isEditable = false;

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
        this.view = view
        this.mainMode = 1;
        this.page = 0
        this.clearTypeOutput()
   
        if (this.entityId > 0) {
            this.getMainValues();
            this.getNPages();
        }
    },
    setEditable() {
        if (this.entityId === 0) { return; }


        const dateAttr = this.view.dateAttributeId;
        const dvs = this.valuesMap[dateAttr];
        
        (this.view.viewAttributes || []).forEach(att => {
            let vals = this.valuesMap[att.attributeId]
            if (!vals) {
                this.valuesMap[att.attributeId] = [];
                vals = this.valuesMap[att.attributeId]
            }
            const startRow = (this.page) * this.view.nRows + 1;
            const endRow = startRow + dvs.length;
            for (let i = startRow; i < endRow; i++) {
                if (vals.find(v => v.seq === i) === undefined) {
                    vals.push({ attributeId: att.attributeId, seq: i, text: null });
                }
            }
        });

        this.isEditable = true;

        originalValuesMap = JSON.parse(JSON.stringify(this.valuesMap));

    },

    saveEdits() {
        if (!this.isEditable) return;

        const added = [];
        const updated = [];
        const removed = [];
         
        this.view.viewAttributes.forEach(a => {
            const oldMap = new Map(originalValuesMap[a.attributeId].map(v => [v["seq"], v]));
            const newMap = new Map(this.valuesMap[a.attributeId].map(v => [v["seq"], v]));

            // Check for additions and updates
            for (const [id, newObj] of newMap.entries()) {
                const oldObj = oldMap.get(id);
                if (newObj?.text !== null && newObj.text !== "") {
                    if (!oldObj.text || oldObj.text === "") {
                        added.push(newObj);
                    } else if (newObj.text !== oldObj.text) {
                        updated.push({ old: oldObj, new: newObj });
                    }
                } else if (oldObj?.text && oldObj.text !== "") {
                    removed.push(oldObj)
                }
            }

            // Check for removals
            for (const [id, oldObj] of oldMap.entries()) {
                if (!newMap.has(id)) {
                    removed.push(oldObj);
                }
            }
        })
        
        this.isEditable = false
       
        console.log(JSON.stringify({ added, updated, removed }, null, '\t'))

        fetchWrapper
            .post('BatchUpdate', { Add: added, Update: updated, Delete: removed})
            .then((response) => {
                console.log("Batch update completed successfully.");
            })
            .catch((error) => {
                console.error("Error occurred while processing batch update.", error);
            });
    },


    setEntity(entityId) {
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
                    this.menu = data
                })
                .catch((error) => console.error(error));
        }
    },
    goHome() {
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
        switch (item.function) {
            case 'SCRN':
                this.setView(this.entityType.views.find(v => v.id == item.parameter1))
                if (item.flags & 32 === 32) this.setEditable();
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
                this.setEditable();
                break;

            case '6':
                this.saveEdits();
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
        if (!this.isAdvanced) {
            this.isAdvanced = true
            this.menu = JSON.parse('{ "id":0, "name":"ADVANCED", "menuItems":[]}')
            this.sideMode = 2
            this.getViews()
            if (this.view.dateAttributeId > 0 && this.menu.menuItems.length === 0) {
                this.menu.menuItems.push({ "name": "Up screen", "function": "2", "seq": 1, "nextMenuId": 0, "startMenuId": 0 })
                this.menu.menuItems.push({ "name": "Down screen", "function": "3", "seq": 3, "nextMenuId": 0, "startMenuId": 0 })
                this.menu.menuItems.push({ "name": "Change", "function": "5", "seq": 2, "nextMenuId": 0, "startMenuId": 0
                })  
            }
        }
    },
    clear() {
        this.view = {}
        this.idValues = []
    },
    keydown(e) {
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
// This regex matches any progressive step of 'PRE', 'POST', or 'HH:MM'
const allowedProgressiveInput = /^(?:P(?:R(?:E)?)?|P(?:O(?:S(?:T)?)?)?|(?:[01]\d?|2[0-3]?)(?::[0-5]?\d?)?)$/

var originalValuesMap = {}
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


