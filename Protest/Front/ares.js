"use strict";
class Ares extends Window {
	static markdown = null;
	static speechOwner = null;
	static dictationOwner = null;

	static TABLE_FORMATS = [
		{label:"Text",  extension:"txt",  Create:(rows, header)=> Ares.TableToText(rows, header)},
		{label:"CSV",   extension:"csv",  Create:rows=> Ares.TableToCsv(rows)},
		{label:"Excel", extension:"xlsx", Create:(rows, header)=> Ares.TableToXlsx(rows, header)}
	];

	static DIAGRAM_FORMATS = [
		{label:"SVG", extension:"svg"},
		{label:"PNG", extension:"png"}
	];

	static DIAGRAM_BACKGROUND = "#c0c0c0"; //the UI's gray, which the persona names for the model to draw on
	static DIAGRAM_EDGE       = 2048;      //pixels on the longer side of a diagram's PNG

	static CHART_TYPES = ["line", "column", "bar", "pie"];
	static CHART = {
		width    : 640,
		plot     : 220, //pixels of a line or column chart's plot height
		pad      : 16,
		font     : "system-ui, sans-serif", //a system font: an SVG image loads no web fonts, and the text is measured in this one
		colors   : ["#0A9BD0", "#C74200", "#539619", "#C78500", "#6e42f7", "#C11F22", "#017777", "#cb0477"],
		other    : "#444444", //a pie's smallest parts past the palette: it stays apart from the seventh color and the first, which it touches
		ink      : "#202020",
		muted    : "#4a4a4a",
		grid     : "#b0b0b0",
		axis     : "#8c8c8c",
		maxPoints: 2000, //of a line chart
		maxBars  : 120   //of a bar or column chart, in all its series, or of a pie
	};

	//An animated chart draws its lines from the left, grows its bars from the baseline or sweeps its pie in from the top, then shows its
	//values. Paused, it waits at its first frame, until it comes into view.
	static CHART_MOTION =
		".draw{stroke-dasharray:1 2;animation:draw .8s ease-out both}" +
		".grow{transform-box:fill-box;animation:grow-y .5s cubic-bezier(.3,.7,.4,1) both}" +
		".right,.left{animation-name:grow-x}" +
		".up{transform-origin:50% 100%}.down{transform-origin:50% 0}.right{transform-origin:0 50%}.left{transform-origin:100% 50%}" +
		".late{animation:fade .3s ease-out both}" +
		"@keyframes draw{from{stroke-dashoffset:1.05}to{stroke-dashoffset:0}}" +
		"@keyframes grow-y{from{transform:scaleY(0)}}" +
		"@keyframes grow-x{from{transform:scaleX(0)}}" +
		"@keyframes fade{from{opacity:0}}" +
		"@media (prefers-reduced-motion:reduce){*{animation:none!important}}";
	static CHART_PAUSED = "*{animation-play-state:paused!important}";
	static CHART_DELAY  = 500; //milliseconds a chart is in view before it plays

	static chartContext = null; //measures a chart's text
	static chartPlays   = 0;    //makes each animated chart's image its own, so it plays from its start

	static REPORT_PREVIEW = 100;

	static MAX_IMAGES       = 3;
	static MAX_CONNECTIONS  = 4;                //connected windows attached to a message, as the server takes them
	static MAX_FILES        = 4;                //text files attached to a message, as the server takes them
	static MAX_FILE_LENGTH  = 128 * 1024;       //characters of each
	static MAX_TITLE_LENGTH = 80;               //of a conversation's title, as the server keeps it
	static IMAGE_EDGE       = 1600;             //pixels on the longer side, enough to read a screen
	static IMAGE_QUALITY    = .85;
	static MAX_IMAGE_FILE   = 32 * 1024 * 1024; //a pasted file, before it is scaled down
	static SCREENSHOT_DELAY = 3;                //seconds to switch away from Pro-test, when the whole screen is shared

	//The text of a message of images alone
	static AttachedImagesText(count) {
		return count === 1 ? "(see attached image)" : "(see attached images)";
	}

	constructor(args) {
		super();

		this.args = args ?? {agent:null, model:null};
		this.connection = null;
		this.settingsController = null;
		this.settingsBusy = false;
		this.agents = [];
		this.modelCatalog = null;
		this.reasoningPreferences = new Map();
		this.modelPreferences = new Map();
		delete this.args.coordinates; //the server picks the scale of a model's points

		if (this.args.agent && this.args.model) {
			//without a level, the model's middle one
			if (typeof this.args.reasoning === "string") this.reasoningPreferences.set(JSON.stringify([this.args.agent, this.args.model]), this.args.reasoning);
			this.modelPreferences.set(this.args.agent, this.args.model);
		}

		this.canUse = false;
		this.messages = [];
		this.savedUsage = null;   //the tokens of the conversation's saved responses
		this.pendingUsage = null; //and of the response it is giving
		this.savedContext = null;   //the tokens of the conversation's last API call, as much of the model's context window
		this.pendingContext = null; //and of the response it is giving
		this.historyLoading = false;
		this.historyDeleting = false;
		this.historyNeedsReload = false;
		this.historyController = null;
		this.historyListController = null;
		this.refreshController = null;
		this.historyQuery = "";
		this.historyLoadedQuery = "";
		this.conversations = [];
		this.conversationShared = false; //whether others see the conversation and write in it
		this.authors = {};               //who wrote in it, by username: {alias, color}
		this.requests = new Map();
		this.conversationViews = new Map();
		this.pendingResponse = null;
		this.pendingController = null;
		this.pendingTimer = null;
		this.approvalAnswers = new Map(); //tool calls answered from this window, by approval id
		this.approvalsInFlight = new Set();
		this.speech = null;
		this.speechSettings = {rate:1, volume:1};
		this.speechVoice = "";
		this.dictation = null;       //the speech recognition typing what the user says into the message
		this.screenStream = null;
		this.screenCountdown = false;
		this.attachments = [];       //the connected windows attached to the message: {key, connection, card}
		this.files = [];             //the text files attached to the message: {name, text, card}
		this.attachmentsTimer = null;

		Window.AddCssDependencies("ares.css");
		Window.AddCssDependencies("list.css");

		this.SetTitle("A.R.E.S.");
		this.SetIcon("mono/ares.svg");

		this.InitializeComponents();
		this.UpdateAuthorization();

		if (this.canUse && this.args.conversationId) {
			this.OpenConversation(this.args.conversationId);
		}
	}

	Close() { //overrides
		this.StopSpeech();
		this.StopDictation(true);
		this.StopSharing();
		for (const request of this.requests.values()) {
			request.controller.abort();
		}

		this.settingsController?.abort();
		this.historyController?.abort();
		this.historyListController?.abort();
		this.refreshController?.abort();
		this.StopHistoryPolling();
		this.layoutObserver?.disconnect();
		clearInterval(this.attachmentsTimer);
		clearTimeout(this.historySearchTimer);
		this.chartObserver?.observer.disconnect();
		super.Close();
	}

	PopOut() { //overrides
		const button = super.PopOut();
		this.ObserveCharts(); //in the document the window moved to
		return button;
	}

	AfterResize() { //overrides
		super.AfterResize();
		this.ObserveCharts(); //popping back in resizes
	}

	//An animated chart plays CHART_DELAY after a quarter of it, or 160 pixels of it, first shows. The observer is of the document the
	//window is in, as it moves when the window pops out or back in, and root is where charts were added.
	ObserveCharts(root = this.content) {
		const view = this.content?.ownerDocument.defaultView;
		if (!view) return;

		if (this.chartObserver?.view !== view) {
			this.chartObserver?.observer.disconnect();
			const observer = new view.IntersectionObserver(entries=> {
				for (const entry of entries) {
					if (entry.intersectionRatio < .25 && entry.intersectionRect.height < 160) continue;

					const image = entry.target;
					if (!image.classList.contains("ares-chart-pending")) continue; //one chart can have two entries

					observer.unobserve(image);
					image.classList.remove("ares-chart-pending");
					setTimeout(()=> {
						image.src = image._play;
						delete image._play;
					}, Ares.CHART_DELAY);
				}
			}, {threshold:[0, .05, .1, .15, .2, .25]});

			this.chartObserver = {view, observer};
			root = this.content;
		}

		for (const image of root.querySelectorAll("img.ares-chart-pending")) {
			this.chartObserver.observer.observe(image);
		}
	}

	UpdateAuthorization() { //overrides
		super.UpdateAuthorization();

		const previouslyAllowed = this.canUse;
		this.canUse = KEEP.authorization.includes("*") || KEEP.authorization.includes("ares:write");

		if (!this.canUse) {
			for (const request of this.requests.values()) {
				request.controller.abort();
			}

			this.settingsController?.abort();
			this.modelCatalog = null;
			this.historyController?.abort();
			this.historyListController?.abort();
			this.refreshController?.abort();
			this.StopHistoryPolling();
			this.conversations = [];

			if (this.historyList) {
				this.RenderHistoryList();
			}

			this.StopSpeech();
			this.StopDictation(true);
			this.StopSharing();
		}

		if (!this.input) return;

		this.starters.hidden = !this.canUse;
		this.UpdateSettingsControls();
		this.UpdateShareControls();
		this.UpdateMicButton();
		this.UpdateHistoryControls();

		if (!this.canUse) {
			this.SetSettingsError("A.R.E.S. access is required. Contact your administrator.");
		}
		else if (!previouslyAllowed && this.settingsInitialized) {
			this.LoadAgents();
			this.LoadHistoryList();

			if (this.pendingResponse) {
				this.ScheduleHistoryPoll();
			}
		}
	}

	InitializeComponents() {
		this.content.style.overflow = "hidden";

		this.content.classList.add("ares-layout");
		this.chatPane = this.content.ownerDocument.createElement("div");
		this.chatPane.className = "ares-chat";
		this.content.appendChild(this.chatPane);
		this.InitializeSidebar();

		this.chatBox = document.createElement("div");
		this.chatBox.className = "ares-box";
		this.chatPane.appendChild(this.chatBox);

		this.starters = this.CreateStarters();
		if (!this.args.conversationId) this.chatBox.appendChild(this.starters);

		this.tokenCounter = document.createElement("span");
		this.tokenCounter.className = "ares-tokens";
		this.tokenCounter.setAttribute("role", "status");
		this.tokenCounter.hidden = true;
		this.chatPane.appendChild(this.tokenCounter);

		this.tokenCount = document.createElement("span");
		this.contextPie = document.createElement("span");
		this.contextPie.className = "ares-context";
		this.contextPie.setAttribute("role", "img");
		this.contextPie.hidden = true;
		this.contextSlice = Ares.CreateContextPie(this.contextPie);
		this.tokenCounter.append(this.tokenCount, this.contextPie);

		this.attachmentsBox = document.createElement("div");
		this.attachmentsBox.className = "ares-attachments";
		this.attachmentsBox.setAttribute("role", "group");
		this.attachmentsBox.setAttribute("aria-label", "Attachments");
		this.attachmentsBox.hidden = true;
		this.chatPane.appendChild(this.attachmentsBox);

		this.input = document.createElement("div");
		this.input.contentEditable = "true";
		this.input.setAttribute("role", "textbox");
		this.input.setAttribute("aria-label", "Ask A.R.E.S.");
		this.input.setAttribute("aria-multiline", "true");
		this.input.className = "ares-input";

		this.chatPane.appendChild(this.input);
		this.defaultElement = this.input;

		this.stopButton = this.content.ownerDocument.createElement("button");
		this.stopButton.type = "button";
		this.stopButton.className = "ares-stop";
		this.stopButton.setAttribute("aria-label", "Stop response");
		this.stopButton.title = "Stop response";
		this.stopButton.hidden = true;
		this.stopButton.onclick = ()=> this.StopResponse();
		this.chatPane.appendChild(this.stopButton);

		this.InitializeSettings();

		this.layoutObserver = new ResizeObserver(()=> this.LayoutComposer());
		this.layoutObserver.observe(this.content);
		this.layoutObserver.observe(this.input);
		this.layoutObserver.observe(this.settingsMenu);
		this.layoutObserver.observe(this.attachmentsBox);

		this.input.onkeydown = event=> this.Input_onkeydown(event);

		//pasted or dropped html can carry an <img> to any url, loaded with the session the moment it lands in the message:
		//only plain text and files get in, the images as base64, like the team chat
		this.input.onpaste = event=> {
			event.preventDefault();
			this.InsertTransfer(event.clipboardData);
		};

		//dropped on the message, like in SFTP: the overlay goes beside it, out of the editable text
		const drop = this.AddDropTarget(this.input, {
			accept : [Window.DRAG_FILES, "text/plain"],
			text   : "Drop files here to attach...",
			onEnter: format=> {
				if (format !== Window.DRAG_FILES) {
					drop.overlay.textContent = "Drop text here to add it to the message...";
				}
			},
			onDrop : (format, data, event)=> this.Input_ondrop(event)
		});
		this.dropArea = drop.overlay;
		this.dropArea.classList.add("ares-drop-area");
		this.input.after(this.dropArea);
	}

	Input_ondrop(event) {
		this.input.focus({preventScroll:true});
		this.InsertTransfer(event.dataTransfer);
	}

	InitializeSettings() {
		const doc = this.content.ownerDocument;
		this.settingsMenu = doc.createElement("div");
		this.settingsMenu.className = "ares-settings";

		this.settingsSummary = doc.createElement("div");
		this.settingsSummary.className = "ares-settings-summary";
		this.settingsSummary.tabIndex = 0;
		this.settingsSummary.setAttribute("role", "button");

		this.settingsPanel = doc.createElement("div");
		this.settingsPanel.className = "ares-settings-panel";
		this.settingsPanel.tabIndex = -1;
		this.settingsPanel.hidden = !!(this.args.agent && this.args.model);
		this.settingsPanel.inert = this.settingsPanel.hidden;

		this.settingsSummary.setAttribute("aria-expanded", String(!this.settingsPanel.hidden));

		const AddSelect = name=> {
			const row = doc.createElement("label");
			row.className = "ares-setting";

			const caption = doc.createElement("span");
			caption.textContent = name;

			const select = doc.createElement("select");
			select.setAttribute("aria-label", name);
			row.append(caption, select);
			this.settingsPanel.appendChild(row);

			return select;
		};

		this.agentSelect = AddSelect("Agent");
		this.modelSelect = AddSelect("Model");

		const reasoningSetting = doc.createElement("label");
		reasoningSetting.className = "ares-setting ares-reasoning-setting";
		const reasoningCaption = doc.createElement("span");
		reasoningCaption.textContent = "Reasoning";

		this.reasoningRange = doc.createElement("input");
		this.reasoningRange.type = "range";
		this.reasoningRange.min = "0";
		this.reasoningRange.step = "1";
		this.reasoningRange.setAttribute("aria-label", "Reasoning");

		this.reasoningDatalist = doc.createElement("datalist");
		this.reasoningDatalist.id = `ares-reasoning-${UI.GenerateUuid()}`;
		this.reasoningDatalist.setAttribute("aria-hidden", "true");
		this.reasoningRange.setAttribute("list", this.reasoningDatalist.id);

		const reasoningSlider = doc.createElement("span");
		reasoningSlider.className = "range-with-ticks";
		reasoningSlider.append(this.reasoningRange, this.reasoningDatalist);

		this.reasoningSpinner = doc.createElement("span");
		this.reasoningSpinner.className = "task-spinner ares-reasoning-spinner";
		this.reasoningSpinner.setAttribute("role", "status");
		this.reasoningSpinner.setAttribute("aria-label", "Loading reasoning levels");
		this.reasoningSpinner.hidden = true;

		this.reasoningValue = doc.createElement("output");
		this.reasoningValue.style.fontWeight = "600";

		reasoningSetting.append(reasoningCaption, reasoningSlider, this.reasoningSpinner, this.reasoningValue);
		this.settingsPanel.appendChild(reasoningSetting);

		this.settingsError = doc.createElement("div");
		this.settingsError.className = "ares-error";
		this.settingsError.setAttribute("role", "alert");
		this.settingsError.hidden = true;
		this.settingsPanel.appendChild(this.settingsError);

		this.modeButton = doc.createElement("button");
		this.modeButton.type = "button";
		this.modeButton.className = "ares-mode";
		this.modeButton.onclick = ()=> this.SetAutonomous(this.args.autonomous !== true);
		this.UpdateModeButton();

		this.micButton = doc.createElement("button");
		this.micButton.type = "button";
		this.micButton.className = "ares-composer-icon ares-mic";
		this.micButton.onclick = ()=> this.IsListening() ? this.StopDictation() : this.StartDictation();

		this.fileButton = doc.createElement("button");
		this.fileButton.type = "button";
		this.fileButton.className = "ares-composer-icon ares-attach-file";
		this.fileButton.title = "Attach files";
		this.fileButton.setAttribute("aria-label", "Attach files to the message");

		this.filePicker = doc.createElement("input");
		this.filePicker.type = "file";
		this.filePicker.multiple = true;
		this.filePicker.hidden = true;
		this.filePicker.onchange = ()=> {
			const files = [...this.filePicker.files];
			this.filePicker.value = "";
			this.InsertFiles(files);
		};
		this.fileButton.onclick = ()=> this.filePicker.click();

		this.connectionsButton = doc.createElement("button");
		this.connectionsButton.type = "button";
		this.connectionsButton.className = "ares-composer-icon ares-connections";
		this.connectionsButton.title = "Connections";
		this.connectionsButton.setAttribute("aria-label", "Attach one of your connected windows to the message");
		this.connectionsButton.setAttribute("aria-haspopup", "menu");
		this.connectionsButton.setAttribute("aria-expanded", "false");
		this.connectionsButton.onclick = ()=> this.SetConnectionsOpen(this.connectionsMenu.hidden);

		this.connectionsMenu = doc.createElement("div");
		this.connectionsMenu.className = "ares-connections-menu";
		this.connectionsMenu.setAttribute("role", "menu");
		this.connectionsMenu.setAttribute("aria-label", "Connections");
		this.connectionsMenu.tabIndex = -1;
		this.connectionsMenu.hidden = true;
		this.connectionsMenu.inert = true;
		this.connectionsMenu.onkeydown = event=> this.ConnectionsMenu_onkeydown(event);

		this.shareButton = doc.createElement("button");
		this.shareButton.type = "button";
		this.shareButton.className = "ares-composer-icon ares-share";
		this.shareButton.onclick = ()=> this.screenStream ? this.StopSharing() : this.StartSharing();

		this.screenshotButton = doc.createElement("button");
		this.screenshotButton.type = "button";
		this.screenshotButton.className = "ares-composer-icon ares-screenshot";
		this.screenshotButton.title = "Add a screenshot";
		this.screenshotButton.setAttribute("aria-label", "Add a screenshot to the message");
		this.screenshotButton.onclick = ()=> this.AddScreenshot();

		this.screenVideo = doc.createElement("video");
		this.screenVideo.className = "ares-share-video";
		this.screenVideo.muted = true;
		this.screenVideo.playsInline = true;
		this.screenVideo.setAttribute("aria-hidden", "true");

		this.settingsMenu.append(this.micButton, this.fileButton, this.filePicker, this.connectionsButton, this.shareButton, this.screenshotButton, this.screenVideo, this.modeButton, this.settingsSummary, this.settingsPanel, this.connectionsMenu);
		this.UpdateShareControls();
		this.UpdateMicButton();
		this.chatPane.appendChild(this.settingsMenu);

		this.agentSelect.onchange = ()=> this.LoadModels(this.agentSelect.value);
		this.modelSelect.onchange = ()=> this.SelectModel(this.modelSelect.value);

		this.reasoningRange.oninput = ()=> {
			this.UpdateReasoningLabel();
			if (!this.connection) return;

			const value = this.GetReasoningLevel();
			this.args.reasoning = value;
			this.reasoningPreferences.set(this.ConnectionKey(), value);
		};

		this.settingsMenu.addEventListener("focusout", event=> {
			if (!this.settingsMenu.contains(event.relatedTarget)) this.SetSettingsOpen(false);
			if (event.relatedTarget !== this.connectionsButton && !this.connectionsMenu.contains(event.relatedTarget)) this.SetConnectionsOpen(false);
		});

		this.settingsSummary.onclick = ()=> this.SetSettingsOpen(this.settingsPanel.hidden);
		this.settingsSummary.onkeydown = event=> {
			if (event.key !== "Enter" && event.key !== " ") return;
			event.preventDefault();
			if (!event.repeat) {
				this.settingsSummary.click();
			}
		};

		this.ConfigureReasoningLevels();
		this.settingsInitialized = true;

		if (!this.settingsPanel.hidden) {
			this.settingsSummary.focus({preventScroll:true});
		}
	}

	SetSettingsOpen(open) {
		if (this.settingsPanel.hidden === !open) return;
		this.settingsPanel.hidden = !open;
		this.settingsPanel.inert = !open;
		this.settingsSummary.setAttribute("aria-expanded", String(open));

		if (open) {
			this.SetConnectionsOpen(false);
			this.settingsSummary.focus({preventScroll:true});
		}

		this.LayoutComposer();

		if (open && !this.settingsController) this.LoadAgents();
	}

	//the list of the user's connected windows, made afresh each time it opens
	SetConnectionsOpen(open) {
		if (this.connectionsMenu.hidden === !open || open && !this.canUse) return;

		if (open) {
			this.SetSettingsOpen(false);
			this.connectionsCaret = this.InputCaret();
			this.FillConnections();
		}
		else {
			this.connectionsCaret = null;
		}

		this.connectionsMenu.hidden = !open;
		this.connectionsMenu.inert = !open;
		this.connectionsButton.setAttribute("aria-expanded", String(open));

		if (open) {
			(this.connectionsMenu.querySelector("[role=menuitem]") ?? this.connectionsMenu).focus({preventScroll:true});
		}
	}

	//The windows that are connected now, each with what it is connected to. Each window says it itself: the classes behind them may not be loaded.
	static ConnectedWindows() {
		return WIN.array
			.map(win=> ({win, connection:typeof win.AresConnection === "function" ? win.AresConnection() : null}))
			.filter(entry=> typeof entry.connection?.tool === "string");
	}

	//two windows connected to the same place attach as one
	static AttachmentKey(connection) {
		return JSON.stringify([connection.tool, connection.kind ?? null, connection.target || null]);
	}

	FillConnections() {
		const doc = this.content.ownerDocument;
		this.connectionsMenu.textContent = "";

		const windows = Ares.ConnectedWindows();
		for (const {win, connection} of windows) {
			const attached = this.attachments.some(attachment=> attachment.key === Ares.AttachmentKey(connection));

			const item = doc.createElement("button");
			item.type = "button";
			item.className = "ares-connection";
			item.setAttribute("role", "menuitem");
			item.tabIndex = -1;
			item.title = win.header.textContent;

			const icon = doc.createElement("span");
			icon.className = "ares-connection-icon";
			if (win.iconPath) icon.style.maskImage = `url("${win.iconPath}")`;

			const text = doc.createElement("span");
			text.className = "ares-connection-text";

			const title = doc.createElement("span");
			title.className = "ares-connection-title";
			title.textContent = win.header.textContent;
			text.appendChild(title);

			const status = attached ? "Attached" : win.aresBadge ? "Controlled by A.R.E.S." : null;
			if (status) {
				const note = doc.createElement("span");
				note.className = "ares-connection-note";
				note.textContent = status;
				text.appendChild(note);
			}

			item.append(icon, text);
			item.onclick = ()=> this.AttachConnection(connection);
			this.connectionsMenu.appendChild(item);
		}

		if (!windows.length) {
			const empty = doc.createElement("div");
			empty.className = "ares-connections-empty";
			empty.textContent = "None of your windows is connected";
			this.connectionsMenu.appendChild(empty);
		}
	}

	ConnectionsMenu_onkeydown(event) {
		const items = [...this.connectionsMenu.querySelectorAll("[role=menuitem]")];
		const index = items.indexOf(this.content.ownerDocument.activeElement);

		switch (event.key) {
		case "Escape":
			this.connectionsButton.focus({preventScroll:true});
			this.SetConnectionsOpen(false);
			break;

		case "ArrowDown":
			items[(index + 1) % items.length]?.focus();
			break;

		case "ArrowUp":
			items[index < 0 ? items.length - 1 : (index - 1 + items.length) % items.length]?.focus();
			break;

		case "Home":
			items[0]?.focus();
			break;

		case "End":
			items.at(-1)?.focus();
			break;

		default:
			return;
		}

		event.preventDefault();
		event.stopPropagation();
	}

	//where the caret is in the message, or null when it is not in it
	InputCaret() {
		const selection = this.input.ownerDocument.getSelection();
		if (!selection?.rangeCount) return null;

		const range = selection.getRangeAt(0);
		return this.input.contains(range.commonAncestorContainer) ? range.cloneRange() : null;
	}

	AttachConnection(connection) {
		const doc = this.input.ownerDocument;
		const caret = this.connectionsCaret;

		this.input.focus({preventScroll:true});
		if (caret && this.input.contains(caret.commonAncestorContainer)) {
			const selection = doc.getSelection();
			selection.removeAllRanges();
			selection.addRange(caret);
		}
		this.SetConnectionsOpen(false);

		if (this.attachments.some(attachment=> attachment.key === Ares.AttachmentKey(connection))) return;

		if (this.attachments.length >= Ares.MAX_CONNECTIONS) {
			this.ConfirmBox(`A message can have up to ${Ares.MAX_CONNECTIONS} connections.`, true, "mono/connect.svg");
			return;
		}

		this.AddAttachment(connection);
		this.LayoutComposer();
	}

	//an attachment's card above the message, with its button to remove it
	AddAttachment(connection) {
		const doc = this.input.ownerDocument;
		const key = Ares.AttachmentKey(connection);
		const card = Ares.CreateConnectionCard(doc, connection, "ready");

		const remove = doc.createElement("button");
		remove.type = "button";
		remove.className = "ares-attachment-remove";
		remove.title = "Remove";
		remove.setAttribute("aria-label", `Remove ${card.querySelector(".ares-tool-title").textContent} ${connection.target ?? ""}`.trim());
		remove.onclick = ()=> this.DetachConnection(key);
		card.querySelector(".ares-tool-header").appendChild(remove);

		this.attachments.push({key, connection, card});
		this.attachmentsBox.appendChild(card);
		this.attachmentsBox.hidden = false;
		this.WatchAttachments();
	}

	DetachConnection(key) {
		const index = this.attachments.findIndex(attachment=> attachment.key === key);
		if (index < 0) return;

		this.attachments.splice(index, 1)[0].card.remove();
		this.attachmentsBox.hidden = this.attachments.length + this.files.length === 0;
		this.WatchAttachments();
		this.LayoutComposer();
		this.input.focus({preventScroll:true});
	}

	//Each conversation keeps its own attachments, like its draft, and empty lists clear them. The windows of a conversation the user comes back to
	//may have disconnected since, which their cards say.
	SetAttachments(connections, files = []) {
		if (!connections.length && !files.length && !this.attachments.length && !this.files.length) return;

		this.attachments = [];
		this.files = [];
		this.attachmentsBox.replaceChildren();
		this.attachmentsBox.hidden = true;
		for (const connection of connections) this.AddAttachment(connection);
		for (const file of files) this.AddFile(file.name, file.text);

		this.WatchAttachments();
		this.CheckAttachments();
		this.LayoutComposer();
	}

	//while there are attachments, their cards follow their windows
	WatchAttachments() {
		if (this.attachments.length && this.attachmentsTimer === null) {
			this.attachmentsTimer = setInterval(()=> this.CheckAttachments(), 2000);
		}
		else if (!this.attachments.length && this.attachmentsTimer !== null) {
			clearInterval(this.attachmentsTimer);
			this.attachmentsTimer = null;
		}
	}

	//Whether a window is still connected to where each attachment was attached from. Each card says if it is ready.
	CheckAttachments() {
		const keys = new Set(Ares.ConnectedWindows().map(entry=> Ares.AttachmentKey(entry.connection)));

		let ready = true;
		for (const attachment of this.attachments) {
			const connected = keys.has(attachment.key);
			Ares.SetConnectionStatus(attachment.card, connected ? "ready" : "disconnected");
			ready &&= connected;
		}
		return ready;
	}

	//A connected window that the user attached to a message, as the card of the tool that works in it, with whether it is ready:
	//ready to be sent with the message, sent with it, or no longer connected.
	static CreateConnectionCard(doc, connection, status) {
		const args = {protocol:connection.kind};
		const tool = {kind:connection.kind};

		const card = doc.createElement("div");
		card.className = "ares-tool ares-attached-connection";
		card.dataset.tool = connection.tool;

		const header = doc.createElement("div");
		header.className = "ares-tool-header";

		const icon = doc.createElement("span");
		icon.className = "ares-tool-icon";
		const iconUrl = Ares.ToolIcon(connection.tool, args, null, tool);
		if (iconUrl) icon.style.maskImage = `url(${iconUrl})`;

		const title = doc.createElement("span");
		title.className = "ares-tool-title";
		title.textContent = Ares.ToolLabel(connection.tool, args, null, tool);

		const target = doc.createElement("span");
		target.className = "ares-tool-target";
		target.textContent = connection.target ?? "";
		target.title = target.textContent;

		const state = doc.createElement("span");
		state.className = "ares-attached-status";

		header.append(icon, title, target, state);
		card.appendChild(header);
		Ares.SetConnectionStatus(card, status);
		return card;
	}

	static CONNECTION_STATUS = {
		ready        : {text:"Ready",         color:()=> UI.PingColor_LightDark(0), tooltip:"Attached to your message. A.R.E.S. can use this window."},
		attached     : {text:"Attached",      color:()=> UI.PingColor_LightDark(0), tooltip:"Attached to this message, for A.R.E.S. to use"},
		disconnected : {text:"Not connected", color:()=> "var(--clr-error)",         tooltip:"The window is no longer connected. Reconnect it, or remove this card."}
	};

	static SetConnectionStatus(card, status) {
		const view = Ares.CONNECTION_STATUS[status];
		const state = card.querySelector(".ares-attached-status");
		state.textContent = view.text;
		state.title = view.tooltip;
		state.style.setProperty("--ares-status-color", view.color());
		card.dataset.status = status;
	}

	UpdateModeButton() {
		const autonomous = this.args.autonomous === true;
		this.modeButton.textContent = autonomous ? "Autonomous" : "Supervised";
		this.modeButton.classList.toggle("ares-mode-autonomous", autonomous);
		this.modeButton.disabled = this.conversationShared;
		this.modeButton.title = this.conversationShared ? "A shared conversation is always supervised." : "";
	}

	//a shared conversation has no autonomous mode: what one user writes could steer the calls that run as another
	SetConversationShared(shared) {
		this.conversationShared = shared;
		if (shared) this.args.autonomous = false;
		this.UpdateModeButton();
	}

	IsOwnMessage(author) {
		return !author || author === KEEP.username;
	}

	AuthorName(author) {
		return this.authors[author]?.alias || author;
	}

	//each conversation has its own mode
	//a new one starts supervised
	SetAutonomous(autonomous) {
		this.args.autonomous = autonomous;
		this.UpdateModeButton();
		if (autonomous) this.ApprovePending();
		this.SaveMode();
	}

	//the mode is saved with the conversation, and applies to the response it is giving
	//a conversation that is not saved yet sends it with its first message
	async SaveMode() {
		const id = this.args.conversationId;
		if (!id || !this.canUse) return;

		try {
			const response = await fetch(`ares/history/mode?id=${encodeURIComponent(id)}&autonomous=${this.args.autonomous === true}`, {method:"POST"});
			if (response.status !== 200) LOADER.HttpErrorHandler(response.status);
			const result = await response.json();
			if (result.error) throw new Error(result.error);
		}
		catch (ex) {
			if (!this.isClosed) this.ConfirmBox(`Unable to save this conversation's mode: ${ex.message ?? ex}`, true, "mono/error.svg");
		}
	}

	//the files, connections and share buttons, and the screenshot one beside them while sharing
	UpdateShareControls() {
		this.fileButton.disabled = !this.canUse;
		this.connectionsButton.disabled = !this.canUse;
		if (!this.canUse) this.SetConnectionsOpen(false);

		const sharing = !!this.screenStream;
		this.shareButton.hidden = !navigator.mediaDevices?.getDisplayMedia;
		this.shareButton.disabled = !this.canUse;
		this.shareButton.classList.toggle("ares-sharing", sharing);
		this.shareButton.setAttribute("aria-pressed", String(sharing));
		this.shareButton.title = sharing ? "Stop sharing" : "Share screen";
		this.shareButton.setAttribute("aria-label", sharing ? "Stop sharing the screen" : "Share a screen or a window");

		this.screenshotButton.hidden = !sharing;
		this.screenshotButton.disabled = !this.canUse || this.screenCountdown;
	}

	async StartSharing() {
		if (!this.canUse || this.screenStream) return;

		let stream;
		try {
			stream = await navigator.mediaDevices.getDisplayMedia({
				video: {frameRate:{ideal:5, max:15}},
				audio: false,
				selfBrowserSurface: "exclude",
				surfaceSwitching: "include"
			});
		}
		catch (ex) {
			if (ex.name !== "NotAllowedError" && ex.name !== "AbortError") {
				this.ConfirmBox(`Unable to share the screen: ${ex.message ?? ex}`, true, "mono/screenshare.svg");
			}
			return;
		}

		if (this.isClosed || !this.canUse || this.screenStream) {
			for (const track of stream.getTracks()) {
				track.stop();
			}
			return;
		}

		this.screenStream = stream;
		stream.getVideoTracks()[0]?.addEventListener("ended", ()=> {
			if (this.screenStream === stream) {
				this.StopSharing();
			}
		});

		this.shareButton.style.backgroundColor = "var(--clr-accent)";

		this.screenVideo.srcObject = stream;
		this.screenVideo.play().catch(()=> {});
		this.UpdateShareControls();
	}

	StopSharing() {
		if (!this.screenStream) return;

		for (const track of this.screenStream.getTracks()) {
			track.stop();
		}

		this.shareButton.style.backgroundColor = "";

		this.screenStream = null;
		this.screenVideo.pause();
		this.screenVideo.srcObject = null;
		this.UpdateShareControls();
	}

	//speech to text, by the browser's speech recognition: on the device where it can, or else through the browser's online service
	static GetSpeechRecognition() {
		return window.SpeechRecognition ?? window.webkitSpeechRecognition ?? null;
	}

	IsListening() {
		return !!this.dictation && !this.dictation.stopped;
	}

	UpdateMicButton() {
		const listening = this.IsListening();
		this.micButton.hidden = !Ares.GetSpeechRecognition();
		this.micButton.disabled = !this.canUse;
		this.micButton.classList.toggle("ares-listening", listening);
		this.micButton.setAttribute("aria-pressed", String(listening));
		this.micButton.title = listening ? "Stop talking" : "Talk";
		this.micButton.setAttribute("aria-label", listening ? "Stop talking to Ares" : "Talk to Ares");
	}

	//what the user says goes in the message as they say it, until they stop or send it
	async StartDictation() {
		const Recognition = Ares.GetSpeechRecognition();
		if (this.isClosed || !this.canUse || this.IsListening() || !Recognition) return;

		Ares.dictationOwner?.StopDictation(true);
		Ares.speechOwner?.StopSpeech(); //or it types what it reads

		const recognition = new Recognition();
		recognition.lang = navigator.language || "en-US";
		recognition.continuous = true;
		recognition.interimResults = true;

		const state = {recognition, interim:null, error:null, stopped:false, aborted:false};
		recognition.onresult = event=> this.Dictation_onresult(state, event);
		recognition.onerror = event=> state.error = event.error;
		recognition.onend = ()=> this.Dictation_onend(state);

		this.dictation = state;
		Ares.dictationOwner = this;
		this.UpdateMicButton();

		//the words go where the caret is, or at the end of the message
		const selection = this.input.ownerDocument.getSelection();
		const inside = selection.rangeCount > 0 && this.input.contains(selection.getRangeAt(0).commonAncestorContainer);
		this.input.focus({preventScroll:true});
		if (!inside) {
			selection.selectAllChildren(this.input);
			selection.collapseToEnd();
		}

		if (typeof Recognition.available === "function" && "processLocally" in recognition) {
			try {
				recognition.processLocally = await Recognition.available({langs:[recognition.lang], processLocally:true}) === "available";
			}
			catch {
				//through the online service
			}
		}

		if (this.dictation !== state) return;
		if (state.stopped) {
			this.EndDictation(state);
			return;
		}

		try {
			recognition.start();
		}
		catch (ex) {
			this.StopDictation(true);
			this.ConfirmBox(`Unable to start speech recognition: ${ex.message ?? ex}`, true, "mono/mic.svg");
		}
	}

	//stops listening: the words it heard by then still come in, unless it is aborted
	StopDictation(abort = false) {
		const state = this.dictation;
		if (!state) return;

		state.stopped = true;
		if (abort) {
			state.aborted = true;
			state.recognition.abort();
			this.EndDictation(state);
		}
		else {
			state.recognition.stop();
			this.UpdateMicButton();
		}
	}

	//the words it was still recognizing stay in the message as they are
	EndDictation(state) {
		state.interim?.replaceWith(state.interim.textContent);
		state.interim = null;
		if (this.dictation !== state) return;

		this.dictation = null;
		if (Ares.dictationOwner === this) Ares.dictationOwner = null;
		this.UpdateMicButton();
	}

	Dictation_onresult(state, event) {
		if (this.isClosed || state.aborted) return;

		let final = "", interim = "";
		for (let i = event.resultIndex; i < event.results.length; i++) {
			const result = event.results[i];
			if (result.isFinal) final += result[0].transcript;
			else interim += result[0].transcript;
		}

		this.TypeDictation(state, final.trim(), interim.trim());
	}

	Dictation_onend(state) {
		this.EndDictation(state);
		if (this.isClosed || state.aborted) return;

		const message = Ares.DictationError(state.error, state.recognition.lang);
		if (message) this.ConfirmBox(message, true, "mono/mic.svg");
	}

	//final words go in the message for good: at the caret while it is in the message, or else after the last ones, or else at its end
	//the words it is still recognizing follow them, greyed out
	TypeDictation(state, final, interim) {
		const doc = this.input.ownerDocument;
		let range = doc.createRange();
		if (state.interim?.isConnected) {
			range.setStartBefore(state.interim);
		}
		else if (this.input.lastChild?.nodeName === "BR") { //the editor's placeholder for its last line
			range.setStartBefore(this.input.lastChild);
		}
		else {
			range.selectNodeContents(this.input);
			range.collapse(false);
		}

		state.interim?.remove();
		state.interim = null;

		const selection = doc.getSelection();
		const caret = doc.activeElement === this.input && selection.rangeCount > 0 && this.input.contains(selection.getRangeAt(0).commonAncestorContainer);
		if (caret) range = selection.getRangeAt(0).cloneRange();

		if (final) {
			const text = doc.createTextNode(Ares.DictationSpacing(this.input, range) + final);
			range.deleteContents();
			range.insertNode(text);
			range.setStartAfter(text);
			range.collapse(true);
		}

		if (interim) {
			state.interim = doc.createElement("span");
			state.interim.className = "ares-dictation";
			state.interim.contentEditable = "false";
			state.interim.textContent = Ares.DictationSpacing(this.input, range) + interim;
			range.deleteContents();
			range.insertNode(state.interim);
			range.setStartBefore(state.interim);
			range.collapse(true);
		}

		if (caret) {
			selection.removeAllRanges();
			selection.addRange(range);
		}
	}

	//a space before dictated words that follow a word, none at the start of a line or after a space
	static DictationSpacing(root, range) {
		const before = range.cloneRange();
		before.setStart(root, 0);

		let last = before.cloneContents();
		while (last.lastChild) last = last.lastChild;
		return last.nodeName !== "BR" && /\S$/.test(before.toString()) ? " " : "";
	}

	static DictationError(error, lang) {
		switch (error) {
		case "not-allowed":            return "The browser blocked the microphone. Allow it in the site settings: browsers allow it over HTTPS only.";
		case "service-not-allowed":    return "The browser's speech recognition is turned off or unavailable.";
		case "audio-capture":          return "No microphone was found.";
		case "network":                return "Speech recognition is unavailable: the browser could not reach its online service.";
		case "language-not-supported": return `Speech recognition does not support ${lang}.`;
		default:                       return null; //no speech, or stopped
		}
	}

	//one frame of the shared screen as a JPEG data URL, at most IMAGE_EDGE pixels on its longer side
	//with the whole screen shared, it counts down first, for the user to bring up what they need help with
	async CaptureScreen() {
		const stream = this.screenStream;
		const track = stream.getVideoTracks()[0];

		this.screenCountdown = true;
		this.UpdateShareControls();

		try {
			if (track?.getSettings().displaySurface === "monitor") {
				this.screenshotButton.classList.add("ares-counting");
				for (let seconds = Ares.SCREENSHOT_DELAY; seconds > 0; seconds--) {
					this.screenshotButton.textContent = String(seconds);
					await new Promise(resolve=> setTimeout(resolve, 1000));
					if (this.screenStream !== stream) throw new Error("Screen sharing stopped.");
				}
			}

			//from the track itself where the browser can, as a hidden page may not draw its video
			let source = null;
			if (typeof ImageCapture === "function" && track) {
				source = await new ImageCapture(track).grabFrame().catch(()=> null);
			}

			if (!source) {
				const video = this.screenVideo;
				if (!video.videoWidth) {
					await new Promise((resolve, reject)=> {
						const timer = setTimeout(()=> reject(new Error("The shared screen sent no picture.")), 5000);
						video.addEventListener("loadeddata", ()=> { clearTimeout(timer); resolve(); }, {once:true});
					});
				}
				source = video;
			}

			try {
				return Ares.EncodeImage(this.content.ownerDocument, source, source.videoWidth ?? source.width, source.videoHeight ?? source.height);
			}
			finally {
				source.close?.();
			}
		}
		finally {
			this.screenshotButton.classList.remove("ares-counting");
			this.screenshotButton.textContent = "";
			this.screenCountdown = false;
			this.UpdateShareControls();
		}
	}

	//an image as the agents read it: a JPEG data URL, at most IMAGE_EDGE pixels on its longer side, white where it was transparent
	static EncodeImage(doc, source, width, height) {
		const scale = Math.min(1, Ares.IMAGE_EDGE / Math.max(width, height));
		const canvas = doc.createElement("canvas");
		canvas.width = Math.max(1, Math.round(width * scale));
		canvas.height = Math.max(1, Math.round(height * scale));

		const context = canvas.getContext("2d");
		context.fillStyle = "#fff";
		context.fillRect(0, 0, canvas.width, canvas.height);
		context.drawImage(source, 0, 0, canvas.width, canvas.height);
		return canvas.toDataURL("image/jpeg", Ares.IMAGE_QUALITY);
	}

	//whether the message has room for one more image, and says so when it has not
	HasRoomForImage() {
		if (this.input.querySelectorAll("img.ares-image").length < Ares.MAX_IMAGES) return true;
		this.ConfirmBox(`A message can have up to ${Ares.MAX_IMAGES} images.`, true, "mono/ares.svg");
		return false;
	}

	//text as plain text, or else its files
	InsertTransfer(data) {
		if (!data) return;

		if (data.files.length) {
			this.InsertFiles([...data.files]);
			return;
		}

		const text = data.getData("text/plain");
		if (text) this.input.ownerDocument.execCommand("insertText", false, text);
	}

	//image files as base64 images in the message, and the rest attached as text files
	async InsertFiles(files) {
		if (!this.canUse || !files.length) return;

		await this.AttachFiles(files.filter(file=> !file.type.startsWith("image/")));

		for (const file of files.filter(file=> file.type.startsWith("image/"))) {
			if (!this.HasRoomForImage()) return;

			if (file.size > Ares.MAX_IMAGE_FILE) {
				this.ConfirmBox("The image is too large.", true, "mono/ares.svg");
				continue;
			}

			let image;
			try {
				const bitmap = await createImageBitmap(file);
				try {
					image = Ares.EncodeImage(this.input.ownerDocument, bitmap, bitmap.width, bitmap.height);
				}
				finally {
					bitmap.close();
				}
			}
			catch {
				if (!this.isClosed) this.ConfirmBox("Unable to read the image. Paste a PNG, JPEG, GIF or WebP image.", true, "mono/ares.svg");
				continue;
			}

			if (this.isClosed) return;
			this.InsertImage(image);
		}
	}

	//text files as cards above the message, sent with it, where the server puts each in a code block
	async AttachFiles(files) {
		for (const file of files) {
			if (this.files.length >= Ares.MAX_FILES) {
				this.ConfirmBox(`A message can have up to ${Ares.MAX_FILES} files.`, true, "mono/file.svg");
				break;
			}

			const tooLong = `${file.name} is too long. A file can have up to ${(Ares.MAX_FILE_LENGTH / 1024).toLocaleString()}K characters.`;
			if (file.size > Ares.MAX_FILE_LENGTH * 4) { //each character is at most 4 bytes in UTF-8
				this.ConfirmBox(tooLong, true, "mono/file.svg");
				continue;
			}

			const text = await file.text().catch(()=> null);
			if (this.isClosed) return;

			if (text === null) {
				this.ConfirmBox(`Unable to read ${file.name}.`, true, "mono/file.svg");
				continue;
			}

			//a binary file, or text in another encoding than UTF-8
			if (text.includes("\0") || text.includes("\uFFFD")) {
				this.ConfirmBox(`${file.name} is not a text file, or is not in UTF-8.`, true, "mono/file.svg");
				continue;
			}

			const normalized = text.replace(/^\uFEFF/, "").replace(/\r\n?/g, "\n");
			if (normalized.length > Ares.MAX_FILE_LENGTH) {
				this.ConfirmBox(tooLong, true, "mono/file.svg");
				continue;
			}

			//another drop may have filled the message, or attached the same file, while this one was read
			if (this.files.length >= Ares.MAX_FILES) break;
			if (this.files.some(attached=> attached.name === file.name && attached.text === normalized)) continue;
			this.AddFile(file.name, normalized);
		}

		this.LayoutComposer();
	}

	AddFile(name, text) {
		const doc = this.input.ownerDocument;
		const file = {name, text, card:Ares.CreateFileCard(doc, name, text)};

		const remove = doc.createElement("button");
		remove.type = "button";
		remove.className = "ares-attachment-remove";
		remove.title = "Remove";
		remove.setAttribute("aria-label", `Remove ${name}`);
		remove.onclick = ()=> this.DetachFile(file);
		file.card.querySelector(".ares-tool-header").appendChild(remove);

		this.files.push(file);
		this.attachmentsBox.appendChild(file.card);
		this.attachmentsBox.hidden = false;
	}

	DetachFile(file) {
		const index = this.files.indexOf(file);
		if (index < 0) return;

		this.files.splice(index, 1);
		file.card.remove();
		this.attachmentsBox.hidden = this.attachments.length + this.files.length === 0;
		this.LayoutComposer();
		this.input.focus({preventScroll:true});
	}

	//an attached text file, as a card like a connection's: its name, lines and size
	static CreateFileCard(doc, name, text) {
		const card = doc.createElement("div");
		card.className = "ares-tool ares-attached-file";

		const header = doc.createElement("div");
		header.className = "ares-tool-header";

		const icon = doc.createElement("span");
		icon.className = "ares-tool-icon";
		icon.style.maskImage = "url(mono/file.svg)";

		const title = doc.createElement("span");
		title.className = "ares-tool-title";
		title.textContent = name;
		title.title = name;

		const size = doc.createElement("span");
		size.className = "ares-tool-target";
		size.textContent = Ares.DescribeFile(text);

		header.append(icon, title, size);
		card.appendChild(header);
		return card;
	}

	//its lines and size as its message keeps it, without the line breaks at its end
	static DescribeFile(text) {
		text = text.replace(/\n+$/, "");
		const lines = text.length === 0 ? 0 : text.split("\n").length;
		return `${lines.toLocaleString()} ${lines === 1 ? "line" : "lines"}, ${UI.SizeToString(new TextEncoder().encode(text).length)}`;
	}

	//A message as the server keeps it: its text, then each file in a code block labeled file and its name, with a fence longer than
	//any run of backticks in the file. The server writes the message it saves, this one is shown until then.
	static WithFiles(text, files) {
		const blocks = files.map(file=> {
			const longest = (file.text.match(/`+/g) ?? []).reduce((max, run)=> Math.max(max, run.length), 0);
			const fence = "`".repeat(Math.max(3, longest + 1));
			return `${fence}file ${file.name.trim().replaceAll("`", "'")}\n${file.text.replace(/\n+$/, "")}\n${fence}`;
		});
		return [text, ...blocks].filter(part=> part.length > 0).join("\n\n");
	}

	static FILE_BLOCK = /^(`{3,})file ([^`\n]+)\n([\s\S]*?)\n\1$/gm;

	//a message's text and its files, taken out of it
	static SplitFiles(text) {
		const files = [];
		const rest = text.replace(Ares.FILE_BLOCK, (block, fence, name, content)=> {
			files.push({name, text:content});
			return "";
		});
		return {text:files.length ? rest.trim() : text, files};
	}

	//a message the user sent: its text, then its files, collapsed to their names
	static RenderUserMessage(element, text, owner) {
		const message = Ares.SplitFiles(text);
		Ares.RenderMarkdown(element, message.text, owner, false); //SVG the user pastes stays as they wrote it

		for (const file of message.files) {
			element.appendChild(Ares.CreateFileBlock(element.ownerDocument, file));
		}
	}

	static CreateFileBlock(doc, file) {
		const details = doc.createElement("details");
		details.className = "ares-file";

		const summary = doc.createElement("summary");
		const name = doc.createElement("span");
		name.className = "ares-file-name";
		name.textContent = file.name;
		name.title = file.name;

		const size = doc.createElement("span");
		size.className = "ares-file-size";
		size.textContent = Ares.DescribeFile(file.text);
		summary.append(name, size);

		const pre = doc.createElement("pre");
		const code = doc.createElement("code");
		code.textContent = file.text;
		pre.appendChild(code);

		details.append(summary, pre);
		Ares.AddCodeCopyButtons(details);
		return details;
	}

	//an image into the message, at the caret when it is there, ready to be sent with it
	InsertImage(source) {
		const doc = this.input.ownerDocument;
		const image = doc.createElement("img");
		image.className = "ares-image";
		image.src = source;
		image.alt = "Image";

		//an image is read asynchronously, by then the caret may have left the message
		const selection = doc.getSelection();
		const range = selection?.rangeCount && this.input.contains(selection.getRangeAt(0).commonAncestorContainer) ? selection.getRangeAt(0) : doc.createRange();
		if (!this.input.contains(range.commonAncestorContainer)) {
			range.selectNodeContents(this.input);
			range.collapse(false);
		}

		range.deleteContents();
		range.insertNode(image);
		range.setStartAfter(image);
		range.collapse(true);
		selection?.removeAllRanges();
		selection?.addRange(range);
		this.input.focus({preventScroll:true});
	}

	//a screenshot into the message
	async AddScreenshot() {
		if (!this.canUse || !this.screenStream || this.screenCountdown || !this.HasRoomForImage()) return;

		let screenshot;
		try {
			screenshot = await this.CaptureScreen();
		}
		catch (ex) {
			if (!this.isClosed) this.ConfirmBox(`Unable to take a screenshot: ${ex.message ?? ex}`, true, "mono/screenshare.svg");
			return;
		}

		if (!this.isClosed) this.InsertImage(screenshot);
	}

	//what a message showed: its images while this window has them, a click zooms one like in the team chat
	CreateImageThumbnail(source, alt = "An image sent with this message") {
		const image = this.content.ownerDocument.createElement("img");
		image.className = "ares-image-thumbnail";
		image.alt = alt;
		image.tabIndex = 0;
		image.addEventListener("load", ()=> this.FollowGrowth(image), {once:true});
		image.src = source;
		this.AttachImagePreview(image);
		return image;
	}

	//An image takes its height once it is decoded, after the chat scrolled to the bottom for its message or card, such as a remote
	//desktop's screenshot. The chat stays at the bottom when it was there before the element grew. An element above the view
	//changes nothing: the view keeps its place.
	FollowGrowth(element) {
		if (this.isClosed || this.restoringHistory || !this.chatBox.contains(element)) return;

		const rect = element.getBoundingClientRect();
		if (rect.bottom <= this.chatBox.getBoundingClientRect().top) return;

		if (this.IsScrolledToBottom(rect.height)) this.chatBox.scrollTop = this.chatBox.scrollHeight;
	}

	static CreateImageNote(doc, count) {
		const note = doc.createElement("div");
		note.className = "ares-image-note";
		note.textContent = count === 1 ? "1 image" : `${count} images`;
		note.title = "Images are not saved in the history";
		return note;
	}

	//A.R.E.S. opens a device's desktop window once the call is approved, as the device's page does. The window names the call's
	//request when it connects, so its session goes to the call. The server logs in with the device's vault credential, or for VNC
	//without one, with the device's saved password: the window passes only the credential's id or the attribute's name.
	OpenDesktop(event) {
		const DesktopWindow = {rdp:Rdp, vnc:Vnc, rustdesk:RustDesk}[event.kind];
		if (!DesktopWindow || typeof event.host !== "string") return;

		const args = {host:event.host, ares:event.request};
		if (Number.isInteger(event.port)) args.port = event.port;
		if (typeof event.file === "string") args.file = event.file;
		if (typeof event.credential === "string") args.credential = event.credential;

		if (event.kind === "vnc" && !args.credential && args.file && typeof event.passwordAttribute === "string") {
			args.passwordAttribute = event.passwordAttribute;
		}

		new DesktopWindow(args); //"Controlled by A.R.E.S." shows once the call works in it
	}

	//autonomous also answers the calls that wait, of a response that began supervised, but not whether to keep going,
	//nor a call that sends a vault credential to a host outside the devices database, which ask in either mode
	ApprovePending() {
		for (const approval of this.pendingResponse?.approvals ?? []) {
			if ((approval.allowed === null || approval.allowed === undefined) && approval.name !== "keep_going" && approval.always !== true) {
				this.AnswerApproval(approval.id, true);
			}
		}
	}

	//the calls that allowing the rest of a response allows: not whether to keep going, nor one that sends a credential to a host outside
	//the devices database, which the user sees one by one
	static AllowsRest(approval) {
		return approval.name !== "keep_going" && approval.credential !== true;
	}

	//rest allows the call and the rest of the response, in either mode: the calls that wait, which the server answers too, and the ones to come
	async AnswerApproval(id, allow, rest = false) {
		const pending = this.pendingResponse;
		const conversationId = this.args.conversationId;
		if (this.isClosed || !this.canUse || !pending || this.approvalsInFlight.has(id) || this.approvalAnswers.has(id)) return;

		const Render = ()=> {
			if (!this.isClosed && this.pendingResponse === pending) {
				this.RenderTools(pending.bubble, pending.tools ?? [], pending.approvals ?? []);
			}
		};

		this.approvalsInFlight.add(id);
		Render();

		try {
			const response = await fetch(`ares/history/approve?id=${encodeURIComponent(conversationId)}&requestId=${encodeURIComponent(pending.requestId)}&call=${encodeURIComponent(id)}&allow=${allow}${rest ? "&rest=true" : ""}`, {method:"POST"});
			if (response.status !== 200) LOADER.HttpErrorHandler(response.status);
			const result = await response.json();
			if (result.error) throw new Error(result.error);

			this.approvalAnswers.set(id, result.answered ? allow : undefined);
			if (rest && result.answered) {
				for (const approval of pending.approvals ?? []) {
					if ((approval.allowed ?? null) === null && !this.approvalAnswers.has(approval.id) && Ares.AllowsRest(approval)) {
						this.approvalAnswers.set(approval.id, true);
					}
				}
			}
		}
		catch (ex) {
			if (!this.isClosed && this.pendingResponse === pending) {
				this.ConfirmBox(`Unable to answer the tool request: ${ex.message ?? ex}`, true, "mono/error.svg");
			}
		}
		finally {
			this.approvalsInFlight.delete(id);
			Render();
			if (!this.isClosed) this.UpdateHistoryControls();
		}
	}

	LayoutComposer() {
		this.historyList.UpdateViewport();
		this.settingsPanel.style.maxHeight = this.connectionsMenu.style.maxHeight = `${Math.max(48, Math.min(240, this.content.clientHeight - 160))}px`;

		const height = this.settingsMenu.offsetHeight;
		this.input.style.bottom = `${height + 16}px`;
		this.stopButton.style.bottom = `${height + 24}px`;
		//the attached connections go between the message and the token counter
		const attached = this.attachmentsBox.hidden ? 0 : this.attachmentsBox.offsetHeight + 4;
		this.input.style.maxHeight = `${Math.max(60, this.content.clientHeight - height - attached - 56)}px`;
		this.attachmentsBox.style.bottom = `${height + this.input.offsetHeight + 20}px`;

		const counter = this.tokenCounter.hidden ? 0 : this.tokenCounter.offsetHeight + 4;
		this.tokenCounter.style.bottom = `${height + this.input.offsetHeight + 20 + attached}px`;
		this.chatBox.style.bottom = `${height + this.input.offsetHeight + 24 + attached + counter}px`;

		//the drop area reaches 20px past each side of the message
		this.dropArea.style.bottom = `${height - 4}px`;
		this.dropArea.style.height = `${this.input.offsetHeight + 40}px`;
	}

	ConnectionKey() {
		return JSON.stringify([this.connection.agent, this.connection.model]);
	}

	ConfigureReasoningLevels() {
		const levels = [...new Set(this.connection?.reasoning ?? [])];

		if (levels.every(value=> value === "false" || value === "true")) levels.sort();

		const values = ["", ...levels];
		if (!this.reasoningLevels || values.length !== this.reasoningLevels.length || values.some((value, index)=> value !== this.reasoningLevels[index])) {
			this.reasoningLevels = values;
			const doc = this.reasoningDatalist.ownerDocument;
			this.reasoningDatalist.replaceChildren(...values.map((level, index)=> {
				const option = doc.createElement("option");
				option.value = String(index);
				option.label = this.GetReasoningLabel(level);
				return option;
			}));
		}

		const saved = this.connection ? this.reasoningPreferences.get(this.ConnectionKey()) ?? Ares.MiddleReasoning(levels) : "";
		const title = this.connection && !levels.length ? "No reasoning levels were provided for this model. The provider default is used." : "";
		if (this.reasoningValue.title !== title) this.reasoningValue.title = title;

		const max = String(this.reasoningLevels.length - 1);
		const value = String(Math.max(0, this.reasoningLevels.indexOf(saved)));
		if (this.reasoningRange.max !== max) this.reasoningRange.max = max;
		if (this.reasoningRange.value !== value) this.reasoningRange.value = value;

		this.UpdateReasoningLabel();
		this.UpdateSettingsControls();
	}

	GetReasoningLevel() {
		return this.reasoningLevels[Number(this.reasoningRange.value)] ?? "";
	}

	//The level of a model the user has not chosen one for: medium, or else the one in the middle, the lower of two.
	//On and off have no middle, and leave it to the provider.
	static MiddleReasoning(levels) {
		if (levels.includes("medium")) return "medium";
		if (!levels.length || levels.every(value=> value === "false" || value === "true")) return "";
		return levels[Math.floor((levels.length - 1) / 2)];
	}

	GetReasoningLabel(value) {
		const names = {"":"Default", false:"Off", true:"On", xhigh:"Extra high"};
		return Object.hasOwn(names, value) ? names[value] : value.charAt(0).toUpperCase() + value.slice(1);
	}

	UpdateReasoningLabel() {
		const label = this.GetReasoningLabel(this.GetReasoningLevel());
		if (this.reasoningValue.textContent !== label) {
			this.reasoningValue.textContent = label;
		}

		if (this.reasoningRange.getAttribute("aria-valuetext") !== label) this.reasoningRange.setAttribute("aria-valuetext", label);
		const model = this.connection?.modelName ?? this.connection?.model;
		const summary = model ? `${model} - ${label}` : "Select model";
		this.SetSettingsSummary(summary);
	}

	SetSettingsSummary(text) {
		const summary = this.settingsSummary;
		if (summary.textContent === text) return;

		const view = summary.ownerDocument.defaultView;
		const animate = summary.textContent && localStorage.getItem("animations") !== "false" && !view.matchMedia("(prefers-reduced-motion: reduce)").matches;
		const previousWidth = animate ? summary.offsetWidth : 0;

		this.settingsSummaryAnimation?.cancel();
		this.settingsSummaryAnimation = null;
		summary.textContent = text;

		if (!previousWidth) return;
		const nextWidth = summary.offsetWidth;
		if (!nextWidth || nextWidth === previousWidth) return;

		this.settingsSummaryAnimation = summary.animate({width:[`${previousWidth}px`, `${nextWidth}px`]}, {duration:200, easing:"ease-out"});
	}

	UpdateSettingsControls() {
		const disabled = !this.canUse || this.settingsBusy;
		if (disabled && this.settingsPanel.contains(this.content.ownerDocument.activeElement)) {
			this.settingsSummary.focus({preventScroll:true});
		}

		for (const [control, value] of [
			[this.agentSelect, disabled || this.agents.length === 0],
			[this.modelSelect, disabled || !this.modelCatalog || this.modelCatalog.agent.id !== this.agentSelect.value],
			[this.reasoningRange, disabled || !this.connection || this.reasoningLevels.length <= 1]
		]) {
			if (control.disabled !== value) control.disabled = value;
		}

		if (this.reasoningSpinner.hidden !== !this.settingsBusy) this.reasoningSpinner.hidden = !this.settingsBusy;
		const busy = String(this.settingsBusy);
		if (this.settingsMenu.getAttribute("aria-busy") !== busy) this.settingsMenu.setAttribute("aria-busy", busy);
	}

	SetSettingsError(text = "") {
		if (this.settingsError.textContent !== text) {
			this.settingsError.textContent = text;
		}

		if (this.settingsError.hidden !== !text) {
			this.settingsError.hidden = !text;
		}
	}

	BeginSettingsRequest(busy) {
		this.settingsController?.abort();
		const controller = new AbortController();
		this.settingsController = controller;
		this.settingsBusy = busy;
		this.UpdateSettingsControls();
		this.SetSettingsError();
		return controller;
	}

	IsCurrentSettings(controller) {
		return !this.isClosed && this.canUse && this.settingsController === controller && !controller.signal.aborted;
	}

	FinishSettingsRequest(controller) {
		if (this.settingsController !== controller) return;
		this.settingsController = null;
		this.settingsBusy = false;
		this.UpdateSettingsControls();
	}

	LoadAgents() { return this.LoadOptions(); }

	LoadModels(agentId) { return this.LoadOptions(agentId); }

	SelectModel(modelId) { return this.LoadOptions(this.agentSelect.value, modelId); }

	async LoadOptions(agentId = null, modelId = null) {
		if (!this.canUse || this.isClosed) return;

		const controller = this.BeginSettingsRequest(agentId !== null || !this.connection || !this.modelCatalog?.reasoningLoaded);
		const ReadOptions = async url=> {
			const response = await fetch(url, {signal:controller.signal, cache:"no-store"});
			if (response.status !== 200) LOADER.HttpErrorHandler(response.status);

			const result = await response.json();
			if (!this.IsCurrentSettings(controller)) {
				throw new Error("The request was canceled.");
			}

			if (result.error) {
				throw new Error(result.error);
			}

			return result;
		};

		const SetOptions = (select, entries, label, value)=> {
			if (select.options.length !== entries.length || entries.some((entry, index)=> entry.id !== select.options[index].value || label(entry) !== select.options[index].text)) {
				select.replaceChildren(...entries.map(entry=> new Option(label(entry), entry.id)));
			}
			if (select.value !== value) select.value = value;
		};

		try {
			const agents = agentId === null ? await ReadOptions("ares/agents") : this.agents;
			const requestedAgent = agentId ?? this.args.agent;
			const agent = requestedAgent ? agents.find(entry=> entry.id === requestedAgent) : agents[0];
			this.agents = agents;

			SetOptions(this.agentSelect, agents, entry=> `${entry.name} (${entry.label})`, agent?.id ?? "");

			if (!agent || this.modelCatalog?.agent.id !== agent.id) {
				this.modelCatalog = null;
				if (this.modelSelect.options.length) this.modelSelect.replaceChildren();
			}

			if (!agents.length) {
				throw new Error("No enabled agents. Add an agent in Infrastructure → A.R.E.S., then reopen this menu.");
			}

			if (!agent) throw new Error("The selected agent is no longer available. Choose an enabled agent.");

			const preferred = this.modelPreferences.get(agent.id) ?? (this.args.agent === agent.id ? this.args.model : null);
			const reuseOptions = agentId === null && this.modelCatalog?.reasoningLoaded && this.connection?.agent === agent.id &&
				this.connection.model === preferred && this.connection.revision === agent.revision;

				let current = this.modelCatalog;

			if (reuseOptions) {
				modelId = preferred;
			}
			else {
				if (!this.settingsBusy) {
					this.settingsBusy = true;
					this.UpdateSettingsControls();
				}
				const url = `ares/models?id=${encodeURIComponent(agent.id)}`;
				const catalog = modelId !== null && this.modelCatalog?.agent.id === agent.id && this.modelCatalog.revision === agent.revision ? this.modelCatalog : await ReadOptions(url);
				if (catalog.agent.id !== agent.id || catalog.agent.name !== agent.name || catalog.agent.type !== agent.type ||
					(agent.revision && catalog.revision !== agent.revision)) throw new Error("The agent settings changed. Close and reopen this menu to refresh the options.");
				if (!catalog.models.length) throw new Error("No models are available for this agent.");

				//the model used last, while the agent offers it, or else the agent's default, or else the first
				modelId ??= [preferred, catalog.defaultModel].find(id=> id && catalog.models.some(model=> model.id === id)) ?? catalog.models[0].id;
				current = catalog.models.some(model=> model.id === modelId) ? await ReadOptions(`${url}&model=${encodeURIComponent(modelId)}`) : catalog;
				if (current.revision !== catalog.revision || current.agent.id !== catalog.agent.id) throw new Error("The agent settings changed. Close and reopen this menu to refresh the options.");
			}

			const model = current.models.find(entry=> entry.id === modelId);
			if (!reuseOptions) {
				SetOptions(this.modelSelect, current.models, entry=> entry.name === entry.id ? entry.id : `${entry.name} (${entry.id})`, model?.id ?? "");
				this.modelCatalog = current;

				if (!model) throw new Error("The selected model is no longer available. Choose another model.");

				this.connection = Object.freeze({
					agent:current.agent.id, agentName:current.agent.name, provider:current.agent.type,
					model:model.id, modelName:model.name, revision:current.revision,
					reasoning:Object.freeze(current.reasoning ?? []),
					context:Number.isFinite(current.context) ? current.context : null
				});
			}

			this.args.agent = this.connection.agent;
			this.args.model = this.connection.model;
			this.modelPreferences.set(this.connection.agent, this.connection.model);

			this.ConfigureReasoningLevels();
			this.args.reasoning = this.GetReasoningLevel();
			this.UpdateTokenCounter();
		}
		catch (ex) {
			if (this.IsCurrentSettings(controller)) {
				this.connection = null;
				this.ConfigureReasoningLevels();
				this.UpdateTokenCounter();
				this.SetSettingsError(ex.message ?? String(ex));
			}
		}
		finally { this.FinishSettingsRequest(controller); }
	}

	InitializeSidebar() {
		const doc = this.content.ownerDocument;
		this.sidebarOpen = typeof this.args.sidebarOpen === "boolean" ? this.args.sidebarOpen : true;
		this.sidebar = doc.createElement("nav");
		this.sidebar.className = "ares-sidebar";
		this.sidebar.id = `ares-sidebar-${UI.GenerateUuid()}`;
		this.sidebar.setAttribute("aria-label", "Conversations");

		//beside the sidebar's toggle
		const toolbar = doc.createElement("div");
		toolbar.className = "ares-sidebar-toolbar";

		this.newConversationButton = doc.createElement("button");
		this.newConversationButton.type = "button";
		this.newConversationButton.className = "with-icon ares-new-chat";
		this.newConversationButton.style.marginLeft = "20px";
		this.newConversationButton.textContent = "New";
		this.newConversationButton.onclick = ()=> this.NewConversation();

		this.findConversationButton = doc.createElement("button");
		this.findConversationButton.type = "button";
		this.findConversationButton.className = "with-icon ares-find-chat";
		this.findConversationButton.textContent = "Find";
		this.findConversationButton.onclick = ()=> this.SetHistorySearchOpen(true);

		toolbar.append(this.newConversationButton, this.findConversationButton);

		this.historySearch = doc.createElement("input");
		this.historySearch.type = "search";
		this.historySearch.className = "ares-history-search";
		this.historySearch.placeholder = "Search";
		this.historySearch.setAttribute("aria-label", "Search conversations");

		this.findConversationButton.onmousedown = event=> event.preventDefault();

		this.historySearch.oninput = ()=> {
			clearTimeout(this.historySearchTimer);
			this.historySearchTimer = setTimeout(()=> this.SearchHistory(), 300);
		};

		this.historySearch.onblur = ()=> {
			if (this.historySearch.value.trim().length === 0) {
				this.SetHistorySearchOpen(false);
			}
		};

		this.sidebar.append(toolbar, this.historySearch);

		this.historyList = new ListBox({onSelect: (id, element)=> {
			if (!this.canUse || this.historyDeleting) return;

			const saved = element._data;
			if (saved.id !== this.args.conversationId || saved.revision !== this.args.conversationRevision || this.historyNeedsReload || this.historyController) {
				this.OpenConversation(saved.id);
			}
			else {
				this.UpdateHistoryControls();
			}
		}});

		this.historyList.list.classList.add("ares-history-list");
		this.historyList.list.classList.remove("no-results");
		this.historyList.list.setAttribute("aria-label", "Saved conversations");
		this.historyList.list.addEventListener("keydown", event=> {
			if (event.target === this.historyList.list && this.canUse && !this.historyDeleting) {
				this.historyList.Keydown(event);
			}
		});

		this.historyList.inflate = (element, entry)=> {
			const words = Ares.SearchWords(this.historyLoadedQuery);

			const label = element.ownerDocument.createElement("div");
			label.className = "ares-conversation-title";
			Ares.Highlight(label, entry.title, words);

			element.appendChild(label);

			const share = element.ownerDocument.createElement("span");
			share.className = "ares-conversation-share";
			share.setAttribute("role", "button");
			share.setAttribute("aria-label", `${entry.shared ? "Stop sharing" : "Share"} conversation: ${entry.title}`);
			share.setAttribute("aria-pressed", String(entry.shared === true));

			const rename = element.ownerDocument.createElement("span");
			rename.className = "ares-conversation-rename";
			rename.setAttribute("role", "button");
			rename.setAttribute("aria-label", `Rename conversation: ${entry.title}`);

			const remove = element.ownerDocument.createElement("span");
			remove.className = "ares-conversation-remove";
			remove.setAttribute("role", "button");
			remove.setAttribute("aria-label", `Remove conversation: ${entry.title}`);

			if (Ares.CanManage(entry)) element.append(share, rename, remove);

			if (entry.snippet) {
				const snippet = element.ownerDocument.createElement("div");
				snippet.className = "ares-conversation-snippet";
				Ares.Highlight(snippet, entry.snippet, words);
				element.appendChild(snippet);
			}

			share.onclick = event=> {
				event.stopPropagation();
				this.ShareConversation(entry.id);
			};

			share.ondblclick = event=> event.stopPropagation();

			rename.onclick = event=> {
				event.stopPropagation();
				this.RenameConversation(entry.id);
			};

			rename.ondblclick = event=> event.stopPropagation();

			remove.onclick = event=> {
				event.stopPropagation();
				this.DeleteConversation(entry.id);
			};

			remove.ondblclick = event=> event.stopPropagation();

			element.onclick = ()=> {
				if (this.canUse && !this.historyDeleting) {
					this.historyList.Select(element);
				}
			};
			element.ondblclick = element.onclick;
		};

		this.historyEmpty = doc.createElement("div");
		this.historyEmpty.className = "ares-history-empty";
		this.historyEmpty.textContent = "No saved conversations.";
		this.historyEmpty.hidden = true;
		this.historyError = doc.createElement("div");
		this.historyError.className = "ares-error";
		this.historyError.setAttribute("role", "alert");
		this.historyError.hidden = true;
		this.sidebar.append(this.historyList.list, this.historyEmpty, this.historyError);

		this.sidebarToggle = doc.createElement("button");
		this.sidebarToggle.type = "button";
		this.sidebarToggle.className = "ares-sidebar-toggle";
		this.sidebarToggle.setAttribute("aria-controls", this.sidebar.id);
		this.content.append(this.sidebar, this.sidebarToggle);

		this.sidebarToggle.onclick = ()=> this.SetSidebarOpen(!this.sidebarOpen);

		this.UpdateSidebarLayout();
	}

	UpdateSidebarLayout() {
		this.content.classList.toggle("ares-sidebar-open", this.sidebarOpen);
		this.sidebar.inert = !this.sidebarOpen;
		this.sidebar.setAttribute("aria-hidden", String(!this.sidebarOpen));
		this.sidebarToggle.setAttribute("aria-expanded", String(this.sidebarOpen));
	}

	SetSidebarOpen(open) {
		if (this.isClosed) return;
		this.sidebarOpen = !!open;
		this.args.sidebarOpen = this.sidebarOpen;

		const hadFocus = this.sidebar.contains(this.content.ownerDocument.activeElement);
		this.UpdateSidebarLayout();

		if (this.sidebarOpen) {
			this.historyList.UpdateViewport();
			this.LoadHistoryList();
		}
		else if (hadFocus) {
			this.sidebarToggle.focus({preventScroll:true});
		}
	}

	static SearchWords(query) {
		return query ? query.split(/\s+/).filter(Boolean) : [];
	}

	static Highlight(element, text, words) {
		if (words.length === 0) {
			element.textContent = text;
			return;
		}

		const {folded, map} = Ares.Fold(text);
		const ranges = [];
		for (const word of words) {
			const target = Ares.Fold(word).folded;
			if (target.length === 0) continue;

			for (let i = folded.indexOf(target); i >= 0; i = folded.indexOf(target, i + 1)) {
				if (i === 0 || !/[\p{L}\p{N}]/u.test(folded[i - 1])) ranges.push([map[i], map[i + target.length]]);
			}
		}

		//one mark for the words that overlap or touch
		const merged = [];
		for (const [start, end] of ranges.sort((a, b)=> a[0] - b[0])) {
			const previous = merged.at(-1);
			if (previous && start <= previous[1]) previous[1] = Math.max(previous[1], end);
			else merged.push([start, end]);
		}

		const nodes = [];
		let last = 0;
		for (const [start, end] of merged) {
			if (start > last) nodes.push(text.slice(last, start));

			const mark = element.ownerDocument.createElement("mark");
			mark.textContent = text.slice(start, end);
			nodes.push(mark);
			last = end;
		}

		nodes.push(text.slice(last));
		element.replaceChildren(...nodes);
	}

	static Fold(text) {
		let folded = "";
		const map = [];
		for (let i = 0; i < text.length;) {
			const character = String.fromCodePoint(text.codePointAt(i));
			const plain = character.normalize("NFD").replace(/\p{M}/gu, "").toLowerCase().replace(/ς/g, "σ");
			folded += plain;
			for (let j = 0; j < plain.length; j++) map.push(i);
			i += character.length;
		}

		map.push(text.length);
		return {folded, map};
	}

	RenderHistoryList() {
		const scroll = this.historyList.list.scrollTop;
		if (this.historyList.list.contains(this.content.ownerDocument.activeElement)) {
			this.historyList.list.focus({preventScroll:true});
		}

		this.historyList.SetItems(this.conversations);

		for (const element of this.HistoryElements()) {
			element.classList.toggle("ares-conversation-match", !!element._data.snippet);
			element.classList.toggle("ares-conversation-managed", Ares.CanManage(element._data));
		}
		this.AddHistoryGroups();

		this.historyList.list.scrollTop = scroll;
		this.historyList.UpdateViewport();
		this.UpdateHistoryEmpty();
		this.UpdateHistoryControls();
	}

	//the conversations of the list, without the titles of its groups
	HistoryElements() {
		return Array.from(this.historyList.list.querySelectorAll(":scope > .list-element"));
	}

	//the shared conversations come first, each group under its title, once there are any
	AddHistoryGroups() {
		const elements = this.HistoryElements();
		if (!elements[0]?._data.shared) return;

		const AddGroup = (title, first)=> {
			if (!first) return;
			const group = first.ownerDocument.createElement("div");
			group.className = "list-group ares-history-group";
			group.dataset.title = title;
			first.before(group);

			if (this.historyLoadedQuery) return; //a search shows all it found

			group.tabIndex = 0;
			group.setAttribute("role", "button");
			group.setAttribute("aria-label", title);
			this.FoldHistoryGroup(group, this.args.foldedGroups?.includes(title) === true);

			group.onclick = ()=> this.ToggleHistoryGroup(group);
			group.onkeydown = event=> {
				if (event.code === "Enter" || event.code === "NumpadEnter" || event.code === "Space") {
					event.preventDefault();
					this.ToggleHistoryGroup(group);
				}
			};
		};

		AddGroup("Shared", elements[0]);
		AddGroup("Private", elements.find(element=> !element._data.shared));
	}

	static GroupElements(group) {
		const elements = [];
		for (let element = group.nextElementSibling; element?.classList.contains("list-element"); element = element.nextElementSibling) {
			elements.push(element);
		}
		return elements;
	}

	FoldHistoryGroup(group, folded) {
		group.setAttribute("aria-expanded", String(!folded));
		for (const element of Ares.GroupElements(group)) {
			element.hidden = folded;
		}
	}

	ToggleHistoryGroup(group) {
		const title = group.dataset.title;
		const folded = group.getAttribute("aria-expanded") === "true";
		const others = (this.args.foldedGroups ?? []).filter(entry=> entry !== title);

		this.args.foldedGroups = folded ? [...others, title] : others;
		this.FoldHistoryGroup(group, folded);
		this.historyList.UpdateViewport();
		this.UpdateHistoryControls();
	}

	//only its owner manages a shared conversation, or anyone once the owner's account is deleted
	static CanManage(entry) {
		return entry.shared !== true || entry.manage === true;
	}

	UpdateHistoryEmpty() {
		this.historyEmpty.textContent = this.historyLoadedQuery ? "No conversations match." : "No saved conversations.";
		this.historyEmpty.hidden = this.conversations.length > 0;
	}

	SetHistorySearchOpen(open) {
		this.sidebar.classList.toggle("ares-history-finding", open);

		if (open) {
			this.historySearch.focus({preventScroll:true});
		}
		else {
			this.historySearch.value = "";
			this.SearchHistory();
		}
	}

	SearchHistory() {
		clearTimeout(this.historySearchTimer);
		const query = this.historySearch.value.trim();
		if (query === this.historyQuery) return;

		this.historyQuery = query;
		this.historyList.list.scrollTop = 0;
		this.LoadHistoryList();
	}

	async LoadHistoryList() {
		if (!this.canUse || this.isClosed) return;
		this.historyListController?.abort();

		const controller = new AbortController();
		this.historyListController = controller;
		this.historyList.list.setAttribute("aria-busy", "true");
		this.historyError.hidden = true;

		const query = this.historyQuery;

		try {
			const response = query
				? await fetch("ares/history/search", {method:"POST", headers:{"Content-Type":"application/json"}, body:JSON.stringify({query}), signal:controller.signal})
				: await fetch("ares/history/list", {signal:controller.signal});
			if (response.status !== 200) LOADER.HttpErrorHandler(response.status);

			const saved = await response.json();
			if (saved.error) throw new Error(saved.error);
			if (!Array.isArray(saved)) throw new Error("The server returned invalid conversation history.");

			if (controller.signal.aborted || this.isClosed || !this.canUse) return;

			saved.sort((a, b)=> (b.shared === true) - (a.shared === true));

			const changed = query !== this.historyLoadedQuery || saved.length !== this.conversations.length || saved.some((entry, index)=> {
				const old = this.conversations[index];
				return entry.id !== old.id || entry.title !== old.title || entry.updatedAt !== old.updatedAt || entry.revision !== old.revision || entry.pending !== old.pending || entry.waiting !== old.waiting || entry.snippet !== old.snippet || entry.shared !== old.shared || entry.manage !== old.manage;
			});

			this.conversations = saved;
			this.historyLoadedQuery = query;
			if (changed) {
				this.RenderHistoryList();
			}
			else {
				this.UpdateHistoryEmpty();
			}
		}
		catch (ex) {
			if (!controller.signal.aborted && !this.isClosed && this.canUse) {
				this.historyError.textContent = ex.message ?? String(ex);
				this.historyError.hidden = false;
				this.historyEmpty.hidden = true;
			}
		}
		finally {
			if (this.historyListController === controller) {
				this.historyListController = null;
				this.historyList.list.removeAttribute("aria-busy");
			}
		}
	}

	UpdateHistoryControls() {
		this.UpdateStopButton();

		const disabled = !this.canUse || this.historyDeleting;
		this.newConversationButton.disabled = disabled;
		this.findConversationButton.disabled = !this.canUse;
		this.historySearch.disabled = !this.canUse;
		this.sidebarToggle.disabled = !this.canUse;
		this.historyList.list.setAttribute("aria-disabled", String(disabled));
		this.historyList.selected = null;

		for (const button of this.chatBox.querySelectorAll(".ares-response-branch")) {
			button.disabled = !this.canUse || this.historyLoading;
		}

		for (const element of this.HistoryElements()) {
			const current = element._data.id === this.args.conversationId;
			element.classList.toggle("ares-current-conversation", current);

			if (current) {
				element.setAttribute("aria-current", "page");
			}
			else {
				element.removeAttribute("aria-current");
			}

			element.style.backgroundColor = "";
			if (current) this.historyList.selected = element;

			const pending = this.IsConversationPending(element._data.id);
			element.classList.toggle("ares-conversation-pending", pending);
			element.setAttribute("aria-busy", String(pending));

			//a conversation that waits for the user to allow or deny a tool call
			const waiting = pending && this.IsConversationWaiting(element._data.id);
			element.classList.toggle("ares-conversation-waiting", waiting);
			if (waiting) {
				element.title = "Waiting for your approval";
				element.setAttribute("aria-description", "Waiting for your approval");
			}
			else {
				element.removeAttribute("title");
				element.removeAttribute("aria-description");
			}
		}

		//a folded group says so in place of its conversations
		for (const group of this.historyList.list.querySelectorAll(":scope > .ares-history-group")) {
			const waiting = group.getAttribute("aria-expanded") === "false" && Ares.GroupElements(group).some(element=> element.classList.contains("ares-conversation-waiting"));
			group.classList.toggle("ares-history-group-waiting", waiting);
			group.title = waiting ? "Waiting for your approval" : "";
		}
	}

	NewConversation() {
		if (this.isClosed || !this.canUse || this.historyDeleting) return;

		this.SaveConversationView();

		this.historyController?.abort();
		this.historyController = null;
		this.historyLoading = false;

		this.StopHistoryPolling();
		this.pendingResponse = null;

		this.StopSpeech();
		this.chatBox.replaceChildren(this.starters);
		this.chatBox.removeAttribute("aria-busy");

		this.messages = [];
		this.lastBubble = null;
		this.historyNeedsReload = false;
		this.savedUsage = this.pendingUsage = null;
		this.savedContext = this.pendingContext = null;
		this.UpdateTokenCounter();

		delete this.args.conversationId;
		delete this.args.conversationRevision;
		this.args.autonomous = false;
		this.authors = {};
		this.SetConversationShared(false);

		this.SetTitle("A.R.E.S.");
		this.RestoreConversationView(null);
		this.UpdateHistoryControls();

		this.input.focus({preventScroll:true});
	}

	//Suggestions for a new conversation: one that is complete is asked at once, and one that needs a detail fills the message box, for
	//the user to finish
	static STARTERS = [
		{icon:"mono/ares.svg",       title:"What can you do?", detail:"Ways A.R.E.S. can help you", prompt:"What can you help me with?"},
		{icon:"mono/reportfile.svg", title:"Daily report",     detail:"Watchdog and Issues",        prompt:"Give me today's report from Watchdog and Issues: the monitors that are down or had outages in the last day, and the issues found, by severity."},
		{icon:"mono/log.svg",        title:"Recent errors",    detail:"Syslog and Windows events",  prompt:"Summarize the latest errors and warnings from syslog and Windows events, grouped by device. Point out anything that keeps repeating."},
		{icon:"mono/lock.svg",       title:"Locked-out users", detail:"Locked or expired accounts", prompt:"Which domain users are locked out, or have an expired account or password?"},
		{icon:"mono/lastseen.svg",   title:"Inactive devices", detail:"Not seen for 30 days",       prompt:"Which devices have not been seen in the last 30 days, and which were never seen?"},
		{icon:"mono/lifeline.svg",   title:"Check a device",   detail:"Health and recent history",  prompt:"Check the health of ", fill:true}
	];

	CreateStarters() {
		const box = document.createElement("div");
		box.className = "ares-starters";

		const heading = document.createElement("div");
		heading.className = "ares-starters-heading";
		heading.textContent = "How can I help?";

		const list = document.createElement("div");
		list.className = "ares-starters-list";

		for (const starter of Ares.STARTERS) {
			const button = document.createElement("button");
			button.type = "button";
			button.className = "ares-starter";
			button.onclick = ()=> this.UseStarter(starter);

			const icon = document.createElement("span");
			icon.className = "ares-starter-icon";
			icon.style.maskImage = `url(${starter.icon})`;

			const title = document.createElement("span");
			title.className = "ares-starter-title";
			title.textContent = starter.title;

			const detail = document.createElement("span");
			detail.className = "ares-starter-detail";
			detail.textContent = starter.detail;

			button.append(icon, title, detail);
			list.appendChild(button);
		}

		box.append(heading, list);
		return box;
	}

	UseStarter(starter) {
		if (this.isClosed || !this.canUse) return;

		this.input.textContent = starter.prompt;
		this.input.focus({preventScroll:true});

		if (starter.fill) {
			const doc = this.input.ownerDocument;
			const range = doc.createRange();
			range.selectNodeContents(this.input);
			range.collapse(false);
			const selection = doc.getSelection();
			selection.removeAllRanges();
			selection.addRange(range);
			return;
		}

		this.Send();
	}

	SaveConversationView() {
		this.conversationViews.set(this.args.conversationId ?? null, {
			draft:this.input.innerHTML, connections:this.attachments.map(attachment=> attachment.connection), files:this.files.map(({name, text})=> ({name, text})), scroll:this.chatBox.scrollTop, follow:this.IsScrolledToBottom()
		});
	}

	RestoreConversationView(id) {
		const view = this.conversationViews.get(id);
		this.input.innerHTML = view?.draft ?? "";
		this.SetAttachments(view?.connections ?? [], view?.files ?? []);
		this.chatBox.scrollTop = !view || view.follow ? this.chatBox.scrollHeight : view.scroll;
	}

	IsConversationPending(id) {
		return this.requests.has(id) || (id === this.args.conversationId && !!this.pendingResponse) || !!this.conversations.find(entry=> entry.id === id)?.pending;
	}

	//Whether a conversation's answer waits for the user to allow or deny a tool call: as its stream in this window says,
	//or the visible one's history, or for others, the history list
	IsConversationWaiting(id) {
		const Unanswered = approvals=> (approvals ?? []).some(approval=> (approval.allowed ?? null) === null && !this.approvalAnswers.has(approval.id));
		const request = this.requests.get(id);
		if (request) return Unanswered(request.approvals);
		if (id === this.args.conversationId && this.pendingResponse) return this.IsOwnMessage(this.pendingResponse.author) && Unanswered(this.pendingResponse.approvals);
		return !!this.conversations.find(entry=> entry.id === id)?.waiting;
	}

	IsThinking() { return this.requests.has(this.args.conversationId) || !!this.pendingResponse; }

	UpdateStopButton() {
		const pending = this.pendingResponse;
		const request = this.requests.get(this.args.conversationId);
		this.stopButton.hidden = !this.canUse || !pending?.requestId || (request?.requestId === pending.requestId && !request.accepted);
		this.stopButton.disabled = !!pending?.stopping;
	}

	async StopResponse() {
		const pending = this.pendingResponse;
		const id = this.args.conversationId;
		if (this.isClosed || !this.canUse || !pending || this.stopButton.hidden || pending.stopping) return;

		pending.stopping = true;
		this.UpdateStopButton();

		try {
			const response = await fetch(`ares/history/stop?id=${encodeURIComponent(id)}&requestId=${encodeURIComponent(pending.requestId)}`, {method:"POST"});
			if (response.status !== 200) LOADER.HttpErrorHandler(response.status);
			const result = await response.json();
			if (result.error) throw new Error(result.error);
			if (this.pendingResponse === pending && this.args.conversationId === id) this.PollConversation();
		}
		catch (ex) {
			if (!this.isClosed && this.canUse && this.pendingResponse === pending) {
				this.ConfirmBox(`Unable to stop response: ${ex.message ?? ex}`, true, "mono/error.svg");
			}
		}
		finally {
			pending.stopping = false;
			if (!this.isClosed) this.UpdateStopButton();
		}
	}

	StopHistoryPolling() {
		clearTimeout(this.pendingTimer);
		this.pendingTimer = null;
		this.pendingController?.abort();
		this.pendingController = null;
	}

	ScheduleHistoryPoll() {
		if (this.isClosed || !this.canUse || !this.pendingResponse || this.requests.has(this.args.conversationId)) return;
		clearTimeout(this.pendingTimer);
		this.pendingTimer = setTimeout(()=> this.PollConversation(), 1500);
	}

	async PollConversation() {
		if (this.isClosed || !this.canUse || !this.pendingResponse || this.pendingController || this.requests.has(this.args.conversationId)) return;
		clearTimeout(this.pendingTimer);
		this.pendingTimer = null;

		const id = this.args.conversationId;
		const pending = this.pendingResponse;
		const controller = new AbortController();

		this.pendingController = controller;

		let timedOut = false;
		const timeout = setTimeout(()=> {
			timedOut = true;
			controller.abort();
		}, 10000);

		try {
			const response = await fetch(`ares/history/get?id=${encodeURIComponent(id)}`, {signal:controller.signal, cache:"no-store"});

			if (response.status !== 200) {
				LOADER.HttpErrorHandler(response.status);
			}

			const saved = await response.json();
			if (controller.signal.aborted || this.isClosed || !this.canUse || this.args.conversationId !== id || this.pendingResponse !== pending) return;

			if (saved.error === "not found" && this.conversationShared) {
				this.ConversationGone();
				return;
			}

			if (saved.error === "not found") {
				this.PendingResponseFailed("This conversation is no longer available. Start a new chat to continue.");
				return;
			}

			if (saved.error) throw new Error(saved.error);

			this.SetConversationShared(saved.shared === true);

			pending.bubble.querySelector(".ares-pending-error")?.remove();
			if (!saved.pending && saved.revision <= this.args.conversationRevision) {
				this.PendingResponseFailed("The response ended but could not be saved. Reopen the conversation or start a new chat to continue.");
				return;
			}

			if (saved.revision !== this.args.conversationRevision || saved.pending?.requestId !== pending.requestId) {
				const response = pending.bubble.closest(".ares-response");
				const expandedReasoning = response.querySelector(":scope > .ares-reasoning[open]");
				this.RestoreConversation(saved, this.IsScrolledToBottom(), expandedReasoning ? pending.requestId : null);
				this.LoadHistoryList();
			}
			else if (saved.pending) {
				if (saved.pending.usage) {
					this.SetPendingUsage(saved.pending.usage, saved.pending.context);
				}
				this.RenderPendingReasoning(saved.pending.reasoningText ?? "");
				this.RenderPendingTools(saved.pending.tools ?? [], saved.pending.approvals ?? []);
				this.RenderPendingResponse(saved.pending.response ?? "");
			}
		}
		catch (ex) {
			if ((!controller.signal.aborted || timedOut) && this.pendingController === controller && !this.isClosed && this.canUse && this.pendingResponse === pending) {
				let error = pending.bubble.querySelector(".ares-pending-error");
				if (!error) {
					error = pending.bubble.ownerDocument.createElement("div");
					error.className = "ares-error ares-pending-error";
					error.setAttribute("role", "alert");
					pending.bubble.appendChild(error);
				}

				error.textContent = `${timedOut ? "Checking the response timed out." : ex.message ?? ex} Retrying...`;
			}
		}
		finally {
			clearTimeout(timeout);
			if (this.pendingController === controller) {
				this.pendingController = null;
				this.ScheduleHistoryPoll();
			}
		}
	}

	RenderReasoning(reply, text, open = false) {
		if (!text) return;

		const response = reply.closest(".ares-response");
		let section = response.querySelector(":scope > .ares-reasoning");
		let content = section?.querySelector(".ares-reasoning-text");
		if (content?._markdownText === text || !text.trim()) return;

		const follow = !this.restoringHistory && this.IsScrolledToBottom();
		if (!section) {
			const doc = response.ownerDocument;
			section = doc.createElement("details");
			section.className = "ares-reasoning";
			section.open = open;

			const summary = doc.createElement("summary");
			summary.textContent = "Reasoning";

			content = doc.createElement("div");
			content.className = "ares-reasoning-text";
			section.append(summary, content);

			if (reply.classList.contains("ares-thinking")) {
				Ares.RenderMarkdown(reply, "Reasoning...");
				Ares.SetPendingStatus(response, "Reasoning...");
			}

			(response.querySelector(":scope > .ares-tools") ?? reply.parentElement).before(section);
		}

		const followReasoning = content.scrollTop + content.clientHeight >= content.scrollHeight - 32;
		Ares.RenderMarkdown(content, text);

		if (followReasoning) {
			content.scrollTop = content.scrollHeight;
		}

		if (follow) {
			this.chatBox.scrollTop = this.chatBox.scrollHeight;
		}
	}

	RenderPendingReasoning(text) {
		const pending = this.pendingResponse;
		if (!pending || !text || text.length < (pending.reasoningText?.length ?? 0)) return;
		pending.reasoningText = text;
		this.RenderReasoning(pending.bubble, text);
	}

	RenderTools(reply, tools, approvals = []) {
		const response = reply.closest(".ares-response");
		let section = response.querySelector(":scope > .ares-tools");
		if (!tools?.length && !approvals?.length && !section) return;

		const follow = !this.restoringHistory && this.IsScrolledToBottom();
		const doc = response.ownerDocument;
		if (!section) {
			section = doc.createElement("div");
			section.className = "ares-tools";

			reply.parentElement.before(section);
		}

		const firstPending = section.querySelector(":scope > .ares-tool-pending");
		for (const tool of (tools ?? []).slice(section._toolCount ?? 0)) {
			const previous = firstPending ? firstPending.previousElementSibling : section.lastElementChild;
			if (Ares.JoinSessionCard(doc, previous, tool)) continue;

			const card = Ares.SessionCallKey(tool) ? Ares.CreateSessionCard(doc, [tool]) : Ares.CreateToolCard(doc, tool);
			if (tool.image) {
				card.querySelector(":scope > .ares-tool-body")?.prepend(this.CreateImageThumbnail(tool.image, "The remote desktop's screenshot"));
			}
			section.insertBefore(card, firstPending);
		}
		section._toolCount = Math.max(section._toolCount ?? 0, tools?.length ?? 0);

		const waiting = new Set(approvals.map(approval=> approval.id));
		for (const entry of section.querySelectorAll(":scope > .ares-tool-pending")) {
			if (!waiting.has(entry.dataset.id)) {
				entry.remove();
			}
		}

		for (const approval of approvals) {
			let entry = Array.from(section.querySelectorAll(":scope > .ares-tool-pending")).find(element=> element.dataset.id === approval.id);
			if (!entry) {
				entry = this.CreateApprovalEntry(doc, approval);
				section.appendChild(entry);
			}
			this.UpdateApprovalEntry(entry, approval);
		}

		if (!section.childElementCount) section.remove();
		if (follow) this.chatBox.scrollTop = this.chatBox.scrollHeight;
	}

	RenderPendingTools(tools, approvals = []) {
		const pending = this.pendingResponse;
		if (!pending || tools.length < (pending.tools?.length ?? 0)) return;
		pending.tools = tools;
		pending.approvals = approvals;
		this.RenderTools(pending.bubble, tools, approvals);
		this.UpdateHistoryControls();
		if (this.args.autonomous === true) this.ApprovePending();
	}

	//the tool card as it will run, and a small box to allow or deny it
	CreateApprovalEntry(doc, approval) {
		const entry = doc.createElement("div");
		entry.className = "ares-tool-pending";
		entry.dataset.id = approval.id;

		const label = Ares.ToolLabel(approval.name, Ares.ParseToolJson(approval.arguments) ?? {}, null, approval);
		const box = doc.createElement("div");
		box.className = "ares-approval";
		box.setAttribute("role", "group");
		box.setAttribute("aria-label", Ares.TOOL_VIEWS[approval.name]?.answers ? label : `Run ${label}?`);

		//only who sent the message answers, as the call runs with their permissions
		const own = this.IsOwnMessage(this.pendingResponse?.author);
		if (!own) {
			const waiting = doc.createElement("span");
			waiting.className = "ares-approval-waiting";
			waiting.dataset.author = this.AuthorName(this.pendingResponse.author);
			box.appendChild(waiting);
		}

		for (const allow of own ? [true, false] : []) {
			const button = doc.createElement("button");
			button.type = "button";
			button.className = allow ? "ares-approval-allow" : "ares-approval-deny";

			const icon = doc.createElement("span");
			icon.className = "ares-approval-icon";
			icon.style.maskImage = `url(${allow ? "mono/checked.svg" : "mono/delete.svg"})`;

			const caption = doc.createElement("span");
			button.append(icon, caption);
			button.onclick = ()=> this.AnswerApproval(approval.id, allow);
			box.appendChild(button);
		}

		//between allow and deny: allows this call and the rest of the response, in either mode
		if (own && Ares.AllowsRest(approval)) {
			const button = doc.createElement("button");
			button.type = "button";
			button.className = "ares-approval-rest";
			button.title = "Allow this call and the rest of this response.";

			const icon = doc.createElement("span");
			icon.className = "ares-approval-icon";
			icon.style.maskImage = "url(mono/fastforward.svg)";

			const caption = doc.createElement("span");
			caption.textContent = "Allow all";
			button.append(icon, caption);
			button.onclick = ()=> this.AnswerApproval(approval.id, true, true);
			box.insertBefore(button, box.querySelector(":scope > .ares-approval-deny"));
		}

		const card = Ares.CreateToolCard(doc, {name:approval.name, arguments:approval.arguments, result:null, kind:approval.kind});

		//a call that is asked in either mode says why, as the server tells it, such as which credential goes where or what outside content
		//the response read, on a line that wraps, as the one-line header may cut it short
		if (approval.always === true && typeof approval.reason === "string" && approval.reason.length > 0) {
			const body = doc.createElement("div");
			body.className = "ares-tool-body";
			body.appendChild(Ares.CreateToolNote(doc, approval.reason, "ares-tool-caution"));
			card.appendChild(body);
		}

		entry.append(card, box);
		return entry;
	}

	//once answered, only the answer stays
	UpdateApprovalEntry(entry, approval) {
		const allowed = approval.allowed ?? this.approvalAnswers.get(approval.id) ?? null;
		const busy = this.approvalsInFlight.has(approval.id);
		const label = Ares.ToolLabel(approval.name, Ares.ParseToolJson(approval.arguments) ?? {}, null, approval);
		const answers = Ares.TOOL_VIEWS[approval.name]?.answers; //a question, rather than a call to allow
		const disabled = String(busy || allowed !== null || this.approvalAnswers.has(approval.id));

		for (const button of entry.querySelectorAll(".ares-approval > button")) {
			button.setAttribute("aria-disabled", disabled);
			if (button.classList.contains("ares-approval-rest")) {
				button.hidden = allowed !== null;
				continue;
			}

			const allow = button.classList.contains("ares-approval-allow");
			const caption = allowed === null ? (allow ? answers?.allow ?? "Allow" : answers?.deny ?? "Deny") : (allow ? answers?.allowed ?? "Allowed" : answers?.denied ?? "Denied");
			button.hidden = allowed !== null && allow !== allowed;
			button.lastChild.textContent = caption;
			button.title = allowed === null && !answers ? `${caption} ${label}` : "";
		}

		const waiting = entry.querySelector(".ares-approval-waiting");
		if (waiting) {
			waiting.textContent = allowed === null ? `Waiting for ${waiting.dataset.author}` : allowed ? answers?.allowed ?? "Allowed" : answers?.denied ?? "Denied";
		}

		entry.querySelector(".ares-approval").dataset.answer = allowed === null ? "" : allowed ? "allowed" : "denied";
	}

	RenderPendingResponse(text) {
		const pending = this.pendingResponse;
		if (!pending || !text || text.length < (pending.response?.length ?? 0)) return;
		pending.response = text;

		const reply = pending.bubble;
		const thinking = reply.classList.contains("ares-thinking");
		if (thinking && !text.trim()) return;
		if (!thinking && reply._markdownText === text) return;

		const follow = this.IsScrolledToBottom();
		const response = reply.closest(".ares-response");
		reply.classList.remove("ares-thinking"); //the reply takes its place, below the reasoning and the tools

		Ares.RenderMarkdown(reply, text, this);
		if (thinking) {
			Ares.SetPendingStatus(response, "Thinking...");
		}

		this.UpdateResponseButtons(response);

		if (follow) {
			this.chatBox.scrollTop = this.chatBox.scrollHeight;
		}
	}

	//A pending response's "Thinking...", right after the response in the chat box, so that it sticks to the bottom of the whole chat box,
	//which an element within the response can not. It shows once the response has more than the placeholder bubble, which sticks itself
	//until then: reasoning, tools or text, as the model can go on reasoning and calling tools after the text of a round.
	//The reply keeps its busy status for screen readers, so this one is only seen
	static CreatePendingStatus(response) {
		Ares.PendingStatus(response)?.remove();

		const doc = response.ownerDocument;
		const wrapper = doc.createElement("div");
		wrapper.className = "ares-pending-status";
		wrapper.setAttribute("aria-hidden", "true");

		const status = doc.createElement("div");
		status.className = "ares-bubble ares-thinking";
		Ares.RenderMarkdown(status, "Thinking...");

		wrapper.appendChild(status);
		response.after(wrapper);
	}

	static PendingStatus(response) {
		const next = response?.nextElementSibling;
		return next?.classList.contains("ares-pending-status") ? next : null;
	}

	static SetPendingStatus(response, text) {
		const status = Ares.PendingStatus(response)?.firstElementChild;
		if (status && status._markdownText !== text) Ares.RenderMarkdown(status, text);
	}

	CompletePendingResponse(text = null) {
		this.savedUsage = Ares.SumUsage([this.savedUsage, this.pendingUsage]);
		this.pendingUsage = null;
		this.savedContext = this.pendingContext ?? this.savedContext;
		this.pendingContext = null;
		this.UpdateTokenCounter();
		this.RefreshContextWindow();

		const reply = this.pendingResponse.bubble;
		const response = reply.closest(".ares-response");
		const follow = this.IsScrolledToBottom();
		reply.classList.remove("ares-thinking");
		reply.removeAttribute("aria-busy");
		reply.removeAttribute("role");
		Ares.PendingStatus(response)?.remove();

		if (text !== null) {
			response.querySelector(":scope > .ares-reasoning")?.remove();
			response.querySelector(":scope > .ares-tools")?.remove();

			const error = reply.ownerDocument.createElement("div");
			error.className = "ares-error";
			error.setAttribute("role", "alert");
			error.textContent = text;
			reply.replaceChildren(error);
			reply._markdownText = "";
		}
		else {
			response._branchRequestId = this.pendingResponse.requestId;
		}

		this.pendingResponse = null;
		this.approvalAnswers.clear();
		this.chatBox.removeAttribute("aria-busy");
		this.UpdateResponseButtons(response);

		if (follow) this.chatBox.scrollTop = this.chatBox.scrollHeight;

		this.UpdateHistoryControls();
	}

	PendingResponseFailed(text) {
		this.historyNeedsReload = true;
		this.CompletePendingResponse(text);
		this.LoadHistoryList();
	}

	RestoreConversation(saved, follow = true, expandedRequestId = null) {
		const scroll = this.chatBox.scrollTop;

		const Cards = ()=> Array.from(this.chatBox.querySelectorAll(".ares-tools > .ares-tool"));
		const opened = this.args.conversationId === saved.id ? Cards().map(card=> card.open === true) : [];

		this.StopSpeech();
		this.chatBox.replaceChildren();
		this.lastBubble = null;
		this.messages = [];
		this.authors = saved.authors ?? {};
		this.restoringHistory = true;

		try {
			let author = null; //of the message that the next response answers
			for (const message of saved.messages) {
				const time = Ares.FormatTimestamp(message.time);
				const incoming = message.role === "assistant";
				if (!incoming) author = message.author ?? saved.owner;

				const bubble = incoming
					? this.CreateTextBubble(message.content, "in", `ares:${message.agent}`, `${message.agentName} - ${message.model}`, "var(--clr-accent)", time, message.status === "completed" ? message.requestId : null)
					: this.CreateUserBubble(message.content, author, time);

				if (incoming && bubble) this.MarkResponse(bubble, author);

				if (!incoming && bubble && message.screenshots > 0) {
					bubble.appendChild(Ares.CreateImageNote(bubble.ownerDocument, message.screenshots));
				}

				if (!incoming && bubble) {
					for (const connection of message.connections ?? []) bubble.appendChild(Ares.CreateConnectionCard(bubble.ownerDocument, connection, "attached"));
				}

				if (incoming && bubble && message.reasoningText) {
					const expanded = expandedRequestId !== null && message.requestId === expandedRequestId;
					this.RenderReasoning(bubble, message.reasoningText, expanded);
				}

				if (incoming && bubble && message.tools?.length) {
					this.RenderTools(bubble, message.tools);
				}

				if (message.status === "interrupted") {
					const reply = this.CreateBubble("in", `ares:${message.agent}`, `${message.agentName} - ${message.model}`, "var(--clr-accent)", time);

					const error = reply.ownerDocument.createElement("div");
					error.className = "ares-error";
					error.textContent = message.error ?? "The response was interrupted. Your message was saved.";
					error.setAttribute("role", "alert");
					reply.appendChild(error);
					this.UpdateResponseButtons(reply.closest(".ares-response"));
				}
				else {
					this.messages.push({role:message.role, content:message.content});
				}
			}

			this.savedUsage = Ares.SumUsage(saved.messages.map(message=> message.usage));
			this.savedContext = saved.messages.findLast(message=> Number.isFinite(message.context))?.context ?? null;
			this.RestorePending(saved);
		}
		finally {
			this.restoringHistory = false;
			this.UpdateTokenCounter();
		}

		this.args.conversationId = saved.id;
		this.args.conversationRevision = saved.revision;
		this.historyNeedsReload = false;

		Cards().forEach((card, i)=> {
			if (opened[i]) card.open = true;
		});

		this.SetTitle(`A.R.E.S. - ${saved.title}`);
		this.chatBox.scrollTop = follow ? this.chatBox.scrollHeight : scroll;
		this.UpdateHistoryControls();
		this.CheckSessions();
	}

	//the message that is being answered, and its response so far, below the saved ones
	RestorePending(saved) {
		this.pendingResponse = saved.pending ?? null;
		this.pendingUsage = null;
		this.pendingContext = null;

		if (!this.pendingResponse) {
			this.chatBox.removeAttribute("aria-busy");
			return;
		}

		const pending = this.pendingResponse;
		const time = Ares.FormatTimestamp(pending.time);
		const request = this.requests.get(saved.id);
		const sent = this.CreateUserBubble(pending.text, pending.author, time);
		if (sent && request?.requestId === pending.requestId && request.images.length) {
			for (const image of request.images) {
				sent.appendChild(this.CreateImageThumbnail(image));
			}
		}
		else if (sent && pending.screenshots > 0) {
			sent.appendChild(Ares.CreateImageNote(sent.ownerDocument, pending.screenshots));
		}

		if (sent) {
			for (const connection of pending.connections ?? []) {
				sent.appendChild(Ares.CreateConnectionCard(sent.ownerDocument, connection, "attached"));
			}
		}

		const reply = this.CreateThinkingBubble(pending.agent, pending.agentName, pending.model, time);
		this.pendingResponse = {...pending, bubble:reply};
		this.MarkResponse(reply, pending.author);
		this.chatBox.setAttribute("aria-busy", "true");

		const text = request?.requestId === pending.requestId && request.responseText.length > (pending.response?.length ?? 0) ? request.responseText : pending.response;
		const reasoningText = request?.requestId === pending.requestId && request.reasoningText.length > (pending.reasoningText?.length ?? 0) ? request.reasoningText : pending.reasoningText;
		const tools = request?.requestId === pending.requestId && request.tools.length > (pending.tools?.length ?? 0) ? request.tools : pending.tools;
		const approvals = request?.requestId === pending.requestId ? request.approvals : pending.approvals;
		this.pendingUsage = (request?.requestId === pending.requestId ? request.usage : null) ?? pending.usage ?? null;
		this.pendingContext = (request?.requestId === pending.requestId ? request.context : null) ?? pending.context ?? null;
		this.RenderPendingReasoning(reasoningText ?? "");
		this.RenderPendingTools(tools ?? [], approvals ?? []);
		this.RenderPendingResponse(text ?? "");
	}

	async OpenConversation(id) {
		if (!this.canUse || this.isClosed || this.historyDeleting) return false;
		this.historyController?.abort();

		const controller = new AbortController();
		this.historyController = controller;
		this.historyLoading = true;
		this.UpdateHistoryControls();

		try {
			const response = await fetch(`ares/history/get?id=${encodeURIComponent(id)}`, {signal:controller.signal, cache:"no-store"});
			if (response.status !== 200) LOADER.HttpErrorHandler(response.status);

			const saved = await response.json();
			if (saved.error) throw new Error(saved.error);
			if (controller.signal.aborted || this.historyController !== controller || this.isClosed || !this.canUse) return false;

			this.SaveConversationView();
			this.StopHistoryPolling();

			//before its waiting calls render, which autonomous answers
			this.args.autonomous = saved.autonomous === true;
			this.SetConversationShared(saved.shared === true);
			this.RestoreConversation(saved);
			this.RestoreConversationView(saved.id);

			if (this.pendingResponse) this.ScheduleHistoryPoll();

			const last = saved.pending ?? saved.messages.findLast(message=> message.agent);
			if (last) {
				this.args.agent = last.agent;
				this.args.model = last.model;
				this.reasoningPreferences.set(JSON.stringify([last.agent, last.model]), last.reasoning ?? "");
				this.modelPreferences.set(last.agent, last.model);
				await this.LoadAgents();
			}

			return true;
		}
		catch (ex) {
			if (!controller.signal.aborted && !this.isClosed) {
				if (id === this.args.conversationId) this.historyNeedsReload = true;
				this.ConfirmBox(`Unable to open conversation: ${ex.message ?? ex}. Start a new conversation if it was deleted by retention.`, true, "mono/error.svg");
			}
			return false;
		}
		finally {
			if (this.historyController === controller) {
				this.historyLoading = false;
				this.historyController = null;
				this.UpdateHistoryControls();
			}
		}
	}

	//a shared conversation changed, in any window: its message, response, title, or whether it is still shared
	SharedConversationChanged(id) {
		if (this.isClosed || !this.canUse || this.historyDeleting) return;

		const request = this.requests.get(id);
		if (request) request.sharedChanged = true; //it refreshes once its response ends

		this.LoadHistoryList();
		this.RefreshConversation(id);
	}

	//brings the conversation on screen up to date with what others did, keeping what the user is writing. Returns false once they can not open it
	async RefreshConversation(id, redraw = false) {
		if (this.isClosed || !this.canUse || this.args.conversationId !== id || this.historyController || this.requests.has(id)) return true;

		if (this.pendingResponse) {
			this.PollConversation();
			return true;
		}

		this.refreshController?.abort();
		const controller = new AbortController();
		this.refreshController = controller;

		try {
			const response = await fetch(`ares/history/get?id=${encodeURIComponent(id)}`, {signal:controller.signal, cache:"no-store"});
			if (response.status !== 200) return true;

			const saved = await response.json();
			if (controller.signal.aborted || this.isClosed || !this.canUse || this.args.conversationId !== id || this.historyController || this.pendingResponse || this.requests.has(id)) return true;

			if (saved.error === "not found") {
				this.ConversationGone();
				return false;
			}

			if (saved.error || saved.revision < this.args.conversationRevision) return true;

			this.SetConversationShared(saved.shared === true);

			if (redraw || this.historyNeedsReload || saved.revision !== this.args.conversationRevision) {
				this.RestoreConversation(saved, this.IsScrolledToBottom());
			}
			else {
				this.authors = saved.authors ?? {};
				this.SetTitle(`A.R.E.S. - ${saved.title}`);

				if (saved.pending) {
					this.RestorePending(saved);
					this.UpdateTokenCounter();
					this.UpdateHistoryControls();
				}
			}

			this.ScheduleHistoryPoll();
		}
		catch {} //a newer refresh took its place, or the server is away: the next change or message catches up
		finally {
			if (this.refreshController === controller) {
				this.refreshController = null;
			}
		}

		return true;
	}

	//what the user was writing goes with them to a new conversation
	ConversationGone() {
		const id = this.args.conversationId;
		this.NewConversation();

		const view = this.conversationViews.get(id);
		this.conversationViews.delete(id);
		if (view) this.ReturnDraft(undefined, view);

		this.ConfirmBox("This conversation was deleted, or is no longer shared.", true, "mono/ares.svg");
	}

	//puts a message that was not sent back in the message box of its conversation, before what the user wrote there since
	ReturnDraft(id, {draft, connections, files}) {
		const visible = this.args.conversationId === id;
		if (visible) this.SaveConversationView();

		const key = id ?? null;
		const view = this.conversationViews.get(key) ?? {draft:"", connections:[], files:[], scroll:0, follow:true};
		const attached = new Set(connections.map(Ares.AttachmentKey));

		this.conversationViews.set(key, {
			...view,
			draft: [draft, view.draft].filter(Boolean).join("<br>"),
			connections: [...connections, ...view.connections.filter(connection=> !attached.has(Ares.AttachmentKey(connection)))],
			files: [...files, ...view.files]
		});

		if (visible) this.RestoreConversationView(key);
	}

	ShareConversation(id) {
		if (this.isClosed || !this.canUse || this.historyDeleting || !id) return;

		const saved = this.conversations.find(entry=> entry.id === id);
		if (!saved) return;

		const share = saved.shared !== true;
		const question = share
			? `Share "${saved.title}" with everyone?\n\nThey can write in it, and see all of it, also files and tool results that their own permissions do not cover.`
			: `Stop sharing "${saved.title}"?\n\nOnly its owner will see it.`;

		this.ConfirmBox(question, false, "mono/share.svg")?.addEventListener("click", async ()=> {
			if (this.isClosed || !this.canUse) return;

			try {
				const response = await fetch(`ares/history/share?id=${encodeURIComponent(id)}&shared=${share}`, {method:"POST"});
				if (response.status !== 200) LOADER.HttpErrorHandler(response.status);

				const result = await response.json();
				if (result.error) throw new Error(result.error);
				if (this.isClosed) return;

				if (share && this.args.conversationId === id) this.SetConversationShared(true);
				this.SharedConversationChanged(id);
			}
			catch (ex) {
				if (!this.isClosed) this.ConfirmBox(`Unable to ${share ? "share" : "stop sharing"} the conversation: ${ex.message ?? ex}`, true, "mono/error.svg");
			}
		});
	}

	async BranchConversation(requestId) {
		const id = this.args.conversationId;
		if (this.isClosed || !this.canUse || this.historyLoading || !id || !requestId) return;

		const controller = new AbortController();
		this.historyController = controller;
		this.historyLoading = true;
		this.UpdateHistoryControls();

		try {
			const response = await fetch(`ares/history/branch?id=${encodeURIComponent(id)}&requestId=${encodeURIComponent(requestId)}`, {
				method: "POST",
				signal: controller.signal
			});

			if (response.status !== 200) LOADER.HttpErrorHandler(response.status);

			const result = await response.json();
			if (result.error) throw new Error(result.error);
			if (controller.signal.aborted || this.isClosed || !this.canUse) return;

			this.LoadHistoryList();
			await this.OpenConversation(result.id);
		}
		catch (ex) {
			if (!controller.signal.aborted && !this.isClosed && this.canUse) {
				this.ConfirmBox(`Unable to branch conversation: ${ex.message ?? ex}`, true, "mono/error.svg");
			}
		}
		finally {
			if (this.historyController === controller) {
				this.historyController = null;
				this.historyLoading = false;
				this.UpdateHistoryControls();
			}
		}
	}

	//Also while it answers: the server keeps the title for the response. The dialog stays open until the title is saved, and says why it was not
	RenameConversation(id) {
		if (this.isClosed || !this.canUse || this.historyDeleting || !id) return;

		const saved = this.conversations.find(entry=> entry.id === id);
		if (!saved) return;

		const dialog = this.DialogBox("140px");
		if (dialog === null) return;

		dialog.innerBox.parentElement.style.maxWidth = "400px";
		dialog.innerBox.style.textAlign = "center";

		const doc = dialog.innerBox.ownerDocument;
		const titleInput = doc.createElement("input");
		titleInput.type = "text";
		titleInput.value = saved.title;
		titleInput.maxLength = Ares.MAX_TITLE_LENGTH;
		titleInput.placeholder = "Conversation title";
		titleInput.setAttribute("aria-label", "Conversation title");
		titleInput.style.marginTop = "20px";
		titleInput.style.width = "min(calc(100% - 8px), 320px)";

		const error = doc.createElement("div");
		error.setAttribute("role", "alert");
		error.style.marginTop = "8px";
		error.style.color = "var(--clr-error)";
		error.hidden = true;

		dialog.innerBox.append(titleInput, error);
		titleInput.focus();
		titleInput.select();

		titleInput.onkeydown = event=> {
			if (event.key === "Enter" && !event.isComposing) dialog.okButton.click();
		};

		let busy = false;
		dialog.okButton.onclick = async ()=> {
			if (busy) return;

			const title = titleInput.value.replace(/\s+/g, " ").trim();
			if (!title) {
				titleInput.focus();
				return;
			}

			if (title === saved.title) {
				dialog.Close();
				return;
			}

			busy = true;
			dialog.okButton.disabled = true;
			error.hidden = true;

			try {
				const response = await fetch(`ares/history/rename?id=${encodeURIComponent(id)}`, {
					method: "POST",
					headers: {"Content-Type":"application/json"},
					body: JSON.stringify({title})
				});
				if (response.status !== 200) LOADER.HttpErrorHandler(response.status);

				const result = await response.json();
				if (result.error) throw new Error(result.error);
				if (typeof result.title !== "string") throw new Error("The server returned an invalid title.");

				dialog.Close();
				if (this.isClosed) return;

				this.SetConversationTitle(id, result.title);
				this.LoadHistoryList();
			}
			catch (ex) {
				error.textContent = `Unable to rename the conversation: ${ex.message ?? ex}`;
				error.hidden = false;
				titleInput.focus();
			}
			finally {
				busy = false;
				dialog.okButton.disabled = false;
			}
		};
	}

	//A conversation's new title, the user's or the one summarized from its first message, in the list and on the window that shows it.
	//A conversation the list does not have yet shows it once the list loads.
	SetConversationTitle(id, title) {
		this.conversations = this.conversations.map(entry=> entry.id === id ? {...entry, title} : entry);
		this.RenderHistoryList();
		if (this.args.conversationId === id) this.SetTitle(`A.R.E.S. - ${title}`);
	}

	//A conversation that answers is deleted all the same: the server stops its response first, and this window's stream of it ends
	DeleteConversation(id) {
		if (this.isClosed || !this.canUse || this.historyLoading || !id) return;

		const saved = this.conversations.find(entry=> entry.id === id);
		const conversation = saved ? `${saved.shared ? "shared " : ""}conversation "${saved.title}"` : "this conversation";
		const question = this.IsConversationPending(id) ? `Stop the response and delete ${conversation} permanently?` : `Delete ${conversation} permanently?`;

		this.ConfirmBox(question, false, "mono/delete.svg")?.addEventListener("click", async ()=> {
			if (this.isClosed || !this.canUse || this.historyLoading) return;
			this.historyLoading = true;
			this.historyDeleting = true;

			this.UpdateHistoryControls();

			try {
				const response = await fetch(`ares/history/delete?id=${encodeURIComponent(id)}`, {method:"POST"});
				if (response.status !== 200) LOADER.HttpErrorHandler(response.status);

				const result = await response.json();
				if (result.error) throw new Error(result.error);
				if (this.isClosed) return;

				const request = this.requests.get(id);
				this.requests.delete(id);

				this.conversations = this.conversations.filter(entry=> entry.id !== id);
				this.RenderHistoryList();
				await this.LoadHistoryList();

				this.historyLoading = false;

				this.historyDeleting = false;
				if (this.args.conversationId === id) {
					this.NewConversation();
				}

				//once the conversation is not shown, for its stream's end to show nothing
				request?.controller.abort();
				this.conversationViews.delete(id);
			}
			catch (ex) {
				if (!this.isClosed) this.ConfirmBox(ex.message ?? ex, true, "mono/error.svg");
			}
			finally {
				this.historyLoading = false;
				this.historyDeleting = false;
				if (!this.isClosed) this.UpdateHistoryControls();
			}
		});
	}

	Input_onkeydown(event) {
		if (event.isComposing) return;

		if (event.key === "Enter" && !event.shiftKey) {
			event.preventDefault();
			this.Send();
		}
		else if (event.key === "Escape") {
			this.ClearInput();
			this.SetAttachments([]);
		}
	}

	ClearInput() {
		this.input.textContent = "";
	}

	async Send(confirmed = false) {
		if (!this.isClosed && this.canUse && this.pendingResponse && !this.IsOwnMessage(this.pendingResponse.author) && this.input.innerHTML.length > 0) {
			this.ConfirmBox(`A.R.E.S. is answering ${this.AuthorName(this.pendingResponse.author)}. Send your message once it is done.`, true, "mono/ares.svg");
			return;
		}

		if (this.isClosed || !this.canUse || !this.connection || this.settingsBusy || this.historyLoading || this.IsThinking()) return;

		if (this.historyNeedsReload) {
			this.ConfirmBox("Reopen this conversation from the side menu or start a new chat before continuing.", true, "mono/error.svg");
			return;
		}

		const files = this.files.map(({name, text})=> ({name, text}));
		if (this.input.innerHTML.length === 0 && !files.length) return;

		if (this.input.innerHTML === "<br>" && !files.length) {
			this.ClearInput();
			return;
		}

		//preserve Markdown indentation and the editor's visual line breaks
		let text = this.input.innerText.replaceAll(" ", " ").replace(/\r\n?/g, "\n").replace(/^\n+|\n+$/g, "");
		const images = Array.from(this.input.querySelectorAll("img.ares-image"), image=> image.src);

		if (text.length > Chat.MAX_TEXT_LENGTH) {
			this.ConfirmBox(`The message is too long, the limit is ${Chat.MAX_TEXT_LENGTH} characters.`, true, "mono/ares.svg");
			return;
		}

		if (images.length > Ares.MAX_IMAGES) {
			this.ConfirmBox(`A message can have up to ${Ares.MAX_IMAGES} images.`, true, "mono/ares.svg");
			return;
		}

		//a message of images alone says so, one of files alone is its files
		if (text.trim().length === 0) {
			if (!images.length && !files.length) return;
			text = images.length ? Ares.AttachedImagesText(images.length) : "";
		}

		if (!this.CheckAttachments()) {
			this.ConfirmBox("An attached window is no longer connected. Reconnect it, or remove its card.", true, "mono/connect.svg");
			return;
		}

		//files that would overflow the model's context window, which drops the start of the conversation to fit, or refuses it
		const fileTokens = Math.ceil(files.reduce((sum, file)=> sum + file.text.length, 0) / 4);
		const contextSize = this.connection.context ?? 0;
		if (!confirmed && fileTokens > 0 && contextSize > 0 && (this.savedContext ?? 0) + fileTokens > contextSize) {
			this.ConfirmBox(`The attached files take about ${Ares.FormatTokens(fileTokens)} tokens, more than the model's context window of ${Ares.FormatTokens(contextSize)} has room for. Send them anyway?`, false, "mono/file.svg")
				?.addEventListener("click", ()=> this.Send(true));
			return;
		}

		//what it heard goes with the message, and what it hears next does not go in the next one
		this.StopDictation(true);

		const attached = this.attachments.map(({connection})=> ({tool:connection.tool, kind:connection.kind ?? undefined, target:connection.target || undefined}));

		const connection = this.connection;
		if (!this.args.conversationId) this.conversationViews.delete(null);
		this.args.conversationId ??= UI.GenerateUuid();
		this.args.conversationRevision ??= 0;

		const conversationId = this.args.conversationId;
		const conversationRevision = this.args.conversationRevision;
		const shared = this.conversationShared;
		const draft = {draft:this.input.innerHTML, connections:this.attachments.map(({connection})=> connection), files};
		const reasoning = this.GetReasoningLevel();
		const requestId = UI.GenerateUuid();
		const controller = new AbortController();
		const request = {controller, requestId, responseText:"", reasoningText:"", tools:[], approvals:[], accepted:false, images};
		this.requests.set(conversationId, request);
		this.UpdateHistoryControls();
		this.chatBox.setAttribute("aria-busy", "true");

		const shown = Ares.WithFiles(text, files);
		const messages = [...this.messages, {role:"user", content:shown}];
		const now = Date.now();
		const nowString = Ares.FormatTimestamp(now);

		const bubble = this.CreateTextBubble(shown, "out", KEEP.username, "", KEEP.color, nowString);
		for (const image of images) {
			bubble.appendChild(this.CreateImageThumbnail(image));
		}

		for (const attachment of attached) {
			bubble.appendChild(Ares.CreateConnectionCard(bubble.ownerDocument, attachment, "attached"));
		}

		bubble.style.color = "var(--clr-pane)";
		bubble.style.backgroundColor = "transparent";
		bubble.style.boxShadow = "var(--clr-pane) 0 0 0 2px inset";

		const reply = this.CreateThinkingBubble(connection.agent, connection.agentName, connection.modelName, nowString);
		this.pendingResponse = {requestId, text:shown, time:now, agent:connection.agent, agentName:connection.agentName, model:connection.model, reasoning, response:"", reasoningText:"", tools:[], approvals:[], screenshots:images.length, connections:attached, author:KEEP.username, bubble:reply};
		this.ClearInput();
		this.SetAttachments([]);

		let terminal = false;
		let recovering = false;
		let refused = null; //why a shared conversation did not take the message, such as another that came first
		let renderFrame = null;
		const IsVisible = ()=> this.args.conversationId === conversationId && this.pendingResponse?.requestId === requestId;
		const RenderReply = ()=> {
			if (renderFrame !== null) cancelAnimationFrame(renderFrame);
			renderFrame = null;
			if (!this.isClosed && IsVisible()) {
				this.RenderPendingReasoning(request.reasoningText);
				this.RenderPendingTools(request.tools, request.approvals);
				this.RenderPendingResponse(request.responseText);
			}
		};

		try {
			const response = await fetch(`ares/chat?id=${encodeURIComponent(connection.agent)}`, {
				method: "POST",
				headers: {"Content-Type":"application/json"},
				body: JSON.stringify({model:connection.model, revision:connection.revision, text, conversationId, conversationRevision, requestId, reasoning:reasoning || undefined, autonomous:this.args.autonomous === true, frames:images.length ? images : undefined, files:files.length ? files : undefined, connections:attached.length ? attached : undefined}),
				signal: controller.signal
			});

			if (response.status !== 200) LOADER.HttpErrorHandler(response.status);

			if (!response.headers.get("Content-Type")?.startsWith("application/x-ndjson")) {
				const result = await response.json();
				throw new Error(result.error ?? "The agent returned an invalid response.");
			}

			let completed = false;
			await Ares.ReadChatStream(response, event=> {
				if (this.isClosed || controller.signal.aborted) throw new Error("The request was canceled.");
				if (completed) throw new Error("The agent returned an invalid response.");

				if (["accepted", "done", "error"].includes(event.type) && event.conversationId === conversationId && Number.isInteger(event.conversationRevision) && IsVisible()) {
					this.args.conversationRevision = event.conversationRevision;
				}

				if (event.type === "error") {
					terminal = true;
					if (IsVisible()) this.historyNeedsReload = event.historySaved === false;
					if (event.refreshOptions && this.connection === connection && this.modelCatalog) this.modelCatalog.reasoningLoaded = false;
					throw new Error(event.error ?? "Unable to get a response from this agent.");
				}

				if (event.type === "accepted" && !request.accepted) {
					request.accepted = true;
					if (IsVisible()) this.UpdateStopButton();
					bubble.style.color = "var(--clr-dark)";
					bubble.style.backgroundColor = "var(--clr-pane)";
					bubble.style.boxShadow = "none";
					this.LoadHistoryList();
				}
				else if (event.type === "reasoning" && request.accepted && typeof event.text === "string") {
					request.reasoningText += event.text;
					if (IsVisible() && renderFrame === null) renderFrame = requestAnimationFrame(RenderReply);
				}
				else if (event.type === "approval" && request.accepted && typeof event.id === "string" && typeof event.name === "string" && typeof event.arguments === "string") {
					const kind = typeof event.kind === "string" ? event.kind : undefined;
					const reason = typeof event.reason === "string" ? event.reason : undefined;
					request.approvals = [...request.approvals, {id:event.id, name:event.name, arguments:event.arguments, allowed:null, kind, always:event.always === true, reason, credential:event.credential === true}];
					if (IsVisible() && renderFrame === null) renderFrame = requestAnimationFrame(RenderReply);
					this.UpdateHistoryControls();
				}
				else if (event.type === "desktop" && request.accepted && typeof event.request === "string") {
					this.OpenDesktop(event);
				}
				else if (event.type === "tool" && request.accepted && typeof event.name === "string" && typeof event.arguments === "string" && typeof event.result === "string") {
					const answered = request.approvals.length;
					request.approvals = request.approvals.filter(approval=> approval.id !== event.id);
					if (request.approvals.length !== answered) this.UpdateHistoryControls();
					//a remote desktop's screenshot shows on its card while this window has it, the history keeps the result alone
					const image = typeof event.image === "string" && event.image.startsWith("data:image/") ? event.image : undefined;
					const kind = typeof event.kind === "string" ? event.kind : undefined;
					const report = event.report && typeof event.report === "object" ? event.report : undefined;
					request.tools.push({id:event.id, name:event.name, arguments:event.arguments, result:event.result, image, kind, report});
					if (IsVisible() && renderFrame === null) renderFrame = requestAnimationFrame(RenderReply);
				}
				else if (event.type === "title" && request.accepted && event.conversationId === conversationId && typeof event.title === "string" && event.title.trim().length > 0) {
					if (!this.isClosed) this.SetConversationTitle(conversationId, event.title);
				}
				else if (event.type === "usage" && request.accepted && event.usage && typeof event.usage === "object") {
					request.usage = event.usage;
					if (Number.isFinite(event.context)) request.context = event.context;
					if (IsVisible()) this.SetPendingUsage(event.usage, request.context);
				}
				else if (event.type === "delta" && request.accepted && typeof event.text === "string") {
					request.responseText += event.text;
					if (IsVisible() && renderFrame === null) renderFrame = requestAnimationFrame(RenderReply);
				}
				else if (event.type === "done" && request.accepted && request.responseText.trim().length > 0) {
					RenderReply();
					completed = true;
					terminal = true;
				}
				else {
					throw new Error("The agent returned an invalid or empty text response.");
				}
			});

			if (!completed) throw new Error("The response was interrupted. Try again.");

			if (IsVisible()) {
				this.messages = [...messages, {role:"assistant", content:request.responseText}];
				this.CompletePendingResponse();
			}
		}
		catch (ex) {
			if (this.isClosed) return;

			recovering = request.accepted && !terminal && !controller.signal.aborted;
			if (IsVisible() && !recovering) {
				const error = controller.signal.aborted ? "A.R.E.S. access is required. Contact your administrator." : ex.message ?? String(ex);
				this.CompletePendingResponse(error);
			}

			if (shared && !request.accepted && !controller.signal.aborted) {
				refused = ex.message ?? String(ex);
				this.ReturnDraft(conversationId, draft);
			}
		}
		finally {
			if (renderFrame !== null) {
				cancelAnimationFrame(renderFrame);
			}

			if (this.requests.get(conversationId) === request) {
				this.requests.delete(conversationId);
			}

			if (!this.isClosed) {
				this.UpdateHistoryControls();
				if (this.canUse) {
					this.LoadHistoryList();
				}

				if (recovering && IsVisible()) {
					this.ScheduleHistoryPoll();
				}
				else if ((shared || this.conversationShared || request.sharedChanged) && await this.RefreshConversation(conversationId, refused !== null) && refused !== null && !this.isClosed) {
					this.ConfirmBox(refused, true, "mono/ares.svg");
				}
			}
		}
	}

	//a message as the team chat shows it: the user's own on the right, the others' on the left, under their name
	CreateUserBubble(text, author, time) {
		const message = this.IsOwnMessage(author)
			? ["out", KEEP.username, "", KEEP.color, time]
			: ["team", author, this.AuthorName(author), this.authors[author]?.color, time];

		return text ? this.CreateTextBubble(text, ...message) : this.CreateBubble(...message);
	}

	//the sessions of a response to someone else are theirs, to take over or close
	MarkResponse(reply, author) {
		reply.closest(".ares-response").classList.toggle("ares-response-others", !this.IsOwnMessage(author));
	}

	CreateThinkingBubble(agent, agentName, model, time) {
		const reply = this.CreateTextBubble("Thinking...", "in", `ares:${agent}`, `${agentName} - ${model}`, "var(--clr-accent)", time);
		reply.classList.add("ares-thinking");
		reply.setAttribute("role", "status");
		reply.setAttribute("aria-busy", "true");

		const response = reply.closest(".ares-response");
		Ares.CreatePendingStatus(response);
		this.UpdateResponseButtons(response);
		return reply;
	}

	AddResponseButtons(response) {
		const readButton = response.ownerDocument.createElement("button");
		readButton.type = "button";
		readButton.className = "ares-speak";
		readButton.setAttribute("aria-pressed", "false");
		readButton.setAttribute("aria-label", "Read response aloud");
		readButton.title = "Read aloud";
		readButton.hidden = true;

		const copyButton = response.ownerDocument.createElement("button");
		copyButton.type = "button";
		copyButton.className = "ares-response-copy";
		copyButton.hidden = true;

		const branchButton = response.ownerDocument.createElement("button");
		branchButton.type = "button";
		branchButton.className = "ares-response-branch";
		branchButton.title = "Branch";
		branchButton.setAttribute("aria-label", "Branch conversation from this reply");
		branchButton.hidden = true;
		branchButton.onclick = ()=> this.BranchConversation(response._branchRequestId);

		let resetTimer = null;

		const ResetFeedback = ()=> {
			clearTimeout(resetTimer);
			resetTimer = null;
			copyButton.classList.remove("ares-copied");
			copyButton.setAttribute("aria-label", "Copy");
			copyButton.title = "Copy";
		};

		ResetFeedback();

		readButton.onclick = ()=> this.StartSpeech(response);

		copyButton.onclick = async ()=> {
			if (copyButton.hidden || copyButton.disabled) return;

			ResetFeedback();
			response.querySelector(":scope > .ares-response-copy-error")?.remove();
			copyButton.disabled = true;

			try {
				await Ares.CopyText(Ares.GetResponseText(response), response.ownerDocument);
				copyButton.classList.add("ares-copied");
				copyButton.setAttribute("aria-label", "Response copied");
				copyButton.title = "Response copied";
				resetTimer = setTimeout(ResetFeedback, 2000);
			}
			catch {
				const error = response.ownerDocument.createElement("div");
				error.className = "ares-error ares-response-copy-error";
				error.setAttribute("role", "alert");
				error.textContent = "Unable to copy. Select the response and copy it manually.";
				response.insertBefore(error, readButton);
			}
			finally {
				copyButton.disabled = false;
			}
		};
		response.append(readButton, copyButton, branchButton);
	}

	static TOOL_VIEWS = {
		dns_lookup : {
			label  : "DNS lookup",
			icon   : "mono/dns.svg",
			target : args=> [args.domain, args.type ?? "A", args.server ? `@${args.server}` : null].filter(Boolean).join(" "),
			render : (doc, body, args, result)=> Ares.RenderDnsResult(doc, body, result)
		},
		mdns_lookup : {
			label  : "mDNS discovery",
			icon   : "mono/dns.svg",
			target : args=> [args.query, args.type ?? "ANY"].filter(Boolean).join(" "),
			render : (doc, body, args, result)=> Ares.RenderDnsResult(doc, body, result)
		},
		ping : {
			label  : "Ping",
			icon   : "mono/ping.svg",
			target : args=> Ares.ToolHosts(args).filter(Boolean).join(", "),
			render : (doc, body, args, result)=> Ares.RenderHostRows(doc, body, Ares.ToolHosts(args), result, Ares.PingStatus)
		},
		arp_ping : {
			label  : "ARP ping",
			icon   : "mono/ping.svg",
			target : args=> Ares.ToolHosts(args).filter(Boolean).join(", "),
			render : (doc, body, args, result)=> Ares.RenderHostRows(doc, body, Ares.ToolHosts(args), result, Ares.ArpStatus)
		},
		traceroute : {
			label  : "Trace route",
			icon   : "mono/traceroute.svg",
			target : args=> Ares.ToolHosts(args).filter(Boolean).join(", "),
			render : (doc, body, args, result)=> Ares.RenderTraceResult(doc, body, result)
		},
		port_scan : {
			label  : "TCP port scan",
			icon   : "mono/portscan.svg",
			target : args=> `${Ares.ToolHosts(args).filter(Boolean).join(", ")} \u00b7 ${Ares.PortRange(args)}`,
			render : (doc, body, args, result)=> Ares.RenderPortScanResult(doc, body, args, result)
		},
		ip_discovery : {
			label  : "IP discovery",
			wide   : true,
			icon   : "mono/ipdiscovery.svg",
			target : (args, result)=> result?.adapter ?? (args.adapter || "Network adapters"),
			render : (doc, body, args, result)=> Ares.RenderDiscoveryResult(doc, body, result)
		},
		mac_lookup : {
			label  : "MAC lookup",
			icon   : "mono/maclookup.svg",
			target : args=> Ares.ToolHosts(args).filter(Boolean).join(", "),
			render : (doc, body, args, result)=> Ares.RenderHostRows(doc, body, Ares.ToolHosts(args), result, Ares.MacStatus)
		},
		ntp : {
			label  : "NTP client",
			icon   : "mono/clock.svg",
			target : args=> args.server || "time.nist.gov",
			render : (doc, body, args, result)=> Ares.RenderNtpResult(doc, body, result)
		},
		snmp_get : {
			label  : "SNMP polling",
			icon   : "mono/snmp.svg",
			target : args=> Ares.SnmpTarget("get", args),
			render : (doc, body, args, result)=> Ares.RenderSnmpResult(doc, body, result)
		},
		snmp_walk : {
			label  : "SNMP polling",
			icon   : "mono/snmp.svg",
			target : args=> Ares.SnmpTarget("walk", args),
			render : (doc, body, args, result)=> Ares.RenderSnmpResult(doc, body, result)
		},
		snmp_traps : {
			label  : "SNMP traps",
			icon   : "mono/trap.svg",
			target : args=> Ares.LogTarget(args),
			render : (doc, body, args, result)=> Ares.RenderLogResult(doc, body, result, Ares.TRAP_COLORS, Ares.TrapText)
		},
		syslog : {
			label  : "Syslog",
			icon   : "mono/syslog.svg",
			target : args=> Ares.LogTarget(args),
			render : (doc, body, args, result)=> Ares.RenderLogResult(doc, body, result, Ares.SYSLOG_COLORS, entry=> [entry.app, entry.message].filter(Boolean).join(": "))
		},
		windows_events : {
			label  : "Windows events",
			icon   : "mono/eventlogger.svg",
			target : args=> Ares.LogTarget(args),
			render : (doc, body, args, result)=> Ares.RenderLogResult(doc, body, result, Ares.EVENT_COLORS, entry=> [[entry.source, entry.eventId].filter(Boolean).join(" "), entry.message].filter(Boolean).join(": "))
		},
		search_devices : {
			label   : "Devices",
			icon    : "mono/devices.svg",
			target  : args=> Ares.DatabaseTarget(args, "All devices"),
			heading : (doc, args, result)=> Ares.DatabaseHeading(doc, result, Ares.DeviceLabel, Ares.DeviceIcon, file=> LOADER.OpenDeviceByFile(file)),
			render  : (doc, body, args, result)=> Ares.RenderDatabaseResult(doc, body, args, result, Ares.DeviceLabel, ["type", "ip", "hostname", "mac address", "serial number"],
				Ares.DeviceIcon, file=> LOADER.OpenDeviceByFile(file))
		},
		search_users : {
			label   : "Users",
			icon    : "mono/users.svg",
			target  : args=> Ares.DatabaseTarget(args, "All users"),
			heading : (doc, args, result)=> Ares.DatabaseHeading(doc, result, Ares.UserLabel, Ares.UserIcon, file=> LOADER.OpenUserByFile(file)),
			render  : (doc, body, args, result)=> Ares.RenderDatabaseResult(doc, body, args, result, Ares.UserLabel, ["username", "e-mail"],
				Ares.UserIcon, file=> LOADER.OpenUserByFile(file))
		},
		terminal_command : Ares.RemoteView("Terminal", "mono/terminal.svg"),
		terminal_session : Ares.RemoteView("Terminal session", "mono/terminal.svg", (id, args)=> new Terminal({attach:id})),
		ssh_command      : Ares.RemoteView("SSH", "mono/ssh.svg"),
		ssh_session      : Ares.RemoteView("SSH session", "mono/ssh.svg", (id, args)=> new Ssh({attach:id, host:args.host ?? ""})),
		winrm_command    : Ares.RemoteView("Remote shell", "mono/remoteshell.svg"),
		winrm_session    : Ares.RemoteView("Remote shell session", "mono/remoteshell.svg", (id, args)=> new RemoteShell({attach:id, host:args.host ?? ""})),
		telnet_command   : Ares.RemoteView("Telnet", "mono/telnet.svg"),
		telnet_session   : Ares.RemoteView("Telnet session", "mono/telnet.svg", (id, args)=> new Telnet({attach:id, host:args.host ?? ""})),
		serial_command   : Ares.RemoteView("RS-232 console", "mono/serialconsole.svg"),
		serial_session   : Ares.RemoteView("RS-232 session", "mono/serialconsole.svg", (id, args)=> new Rs232({attach:id})),
		remote_desktop : {
			label   : (args, result, tool)=> Ares.DESKTOP_PROTOCOLS[Ares.DesktopKind(args, result, tool)]?.label ?? "Remote desktop",
			icon    : (args, result, tool)=> Ares.DESKTOP_PROTOCOLS[Ares.DesktopKind(args, result, tool)]?.icon ?? "mono/remote.svg",
			wide    : true,
			target  : (args, result)=> Ares.DesktopTarget(args, result),
			tooltip : (args, result)=> [Ares.DesktopTarget(args, result), result?.done].filter(Boolean).join("\n"),
			oneLine : result=> !!result?.session,
			render  : (doc, body, args, result, tool)=> Ares.RenderDesktopResult(doc, body, result, !!tool.image)
		},
		wake_device : {
			label  : "Wake-on-LAN",
			icon   : "mono/wol.svg",
			target : args=> args.device ?? "",
			render : (doc, body, args, result)=> {
				if (result?.status === "ok") body.appendChild(Ares.CreateToolNote(doc, "Sent the wake-up packet"));
			}
		},
		user_lockout : {
			label  : "Lock-out",
			icon   : "mono/lock.svg",
			target : args=> args.user ?? "",
			render : (doc, body, args, result)=> {
				if (!result?.user) return;
				const color = result.lockedOut ? "var(--clr-error)" : result.domainUser ? Ares.GOOD_COLOR : "rgb(128,148,168)";
				const state = result.lockedOut ? `Locked out at ${result.lockedOutAt}` : result.domainUser ? "Not locked out" : "Not a domain user";
				body.appendChild(Ares.CreateToolRow(doc, color, String(result.user), state));
			}
		},
		device_history : {
			label  : "Device history",
			wide   : true,
			icon   : "mono/lifeline.svg",
			target : args=> [args.device, `${args.days ?? 30} days`].filter(Boolean).join(" \u00b7 "),
			render : (doc, body, args, result)=> Ares.RenderHistoryResult(doc, body, result)
		},
		last_seen : {
			label  : "Last seen",
			wide   : true,
			icon   : "mono/lastseen.svg",
			target : args=> args.device ? String(args.device) : `Not seen for ${args.days ?? 30} days`,
			render : (doc, body, args, result)=> Ares.RenderLastSeenResult(doc, body, result)
		},
		watchdog : {
			label  : "Watchdog",
			wide   : true,
			icon   : "mono/watchdog.svg",
			target : args=> [args.name ? `"${args.name}"` : "All monitors", `${args.days ?? 7} days`].join(" \u00b7 "),
			render : (doc, body, args, result)=> Ares.RenderWatchdogResult(doc, body, result)
		},
		issues : {
			label  : "Issues",
			wide   : true,
			icon   : "mono/issues.svg",
			target : args=> args.scan === true || args.scan === "true" ? "Start a scan" : [args.name ? `"${args.name}"` : "All entries", `${args.severity ?? "warning"} and above`].join(" \u00b7 "),
			render : (doc, body, args, result)=> Ares.RenderIssuesResult(doc, body, result)
		},
		change_history : {
			label  : "Change history",
			wide   : true,
			icon   : "mono/timeline.svg",
			target : args=> [args.device ?? args.user, `${args.days ?? 90} days`].filter(Boolean).join(" \u00b7 "),
			render : (doc, body, args, result)=> Ares.RenderChangeResult(doc, body, result)
		},
		network_zones : {
			label  : "Zones",
			wide   : true,
			icon   : "mono/router.svg",
			target : args=> args.address ? String(args.address) : "All zones",
			render : (doc, body, args, result)=> Ares.RenderRangeResult(doc, body, result?.zones, result, zone=> zone.color, zone=> zone.vlan ? `VLAN ${zone.vlan}` : null)
		},
		dhcp_ranges : {
			label  : "DHCP ranges",
			wide   : true,
			icon   : "mono/dhcp.svg",
			target : args=> args.address ? String(args.address) : "All ranges",
			render : (doc, body, args, result)=> Ares.RenderRangeResult(doc, body, result?.ranges, result)
		},
		create_report : {
			label  : "Report",
			wide   : true,
			icon   : "mono/reportfile.svg",
			target : args=> String(args.title ?? ""),
			render : (doc, body, args, result, tool)=> Ares.RenderReportResult(doc, body, result, tool.report)
		},
		//after many rounds of tools, or many of the calls a model asked for at once, a response asks whether to keep going,
		//its answer stays as the card
		keep_going : {
			label   : (args, result)=> !result ? "Keep going?" : result.continued ? "Continued" : "Stopped",
			icon    : "mono/ares.svg",
			target  : (args, result)=> {
				const progress = args.calls !== undefined ? `${args.ran} of ${args.calls} tools called at once` : `${args.rounds} rounds of tools`;
				return result ? `after ${progress}` : `${progress} so far`;
			},
			oneLine : result=> !!result,
			render  : ()=> {},
			answers : {allow:"Continue", deny:"Stop", allowed:"Continued", denied:"Stopped"}
		},
		wmi_query : {
			label  : "WMI client",
			icon   : "mono/wmi.svg",
			target : args=> [args.target, args.namespace && String(args.namespace).toUpperCase() !== "CIMV2" ? `root\\${args.namespace}` : null, args.query].filter(Boolean).join(" \u00b7 "),
			render : (doc, body, args, result)=> Ares.RenderWmiResult(doc, body, result)
		}
	};

	static ParseToolJson(text) {
		try {
			return JSON.parse(text);
		}
		catch {
			return null;
		}
	}

	static ToolHosts(args) {
		return String(args.query ?? "").split(";").map(host=> host.trim());
	}

	static ToolLabel(name, args, result, tool = null) {
		const label = Ares.TOOL_VIEWS[name]?.label;
		return (typeof label === "function" ? label(args, result, tool) : label) ?? name;
	}

	static ToolIcon(name, args, result, tool = null) {
		const icon = Ares.TOOL_VIEWS[name]?.icon;
		return typeof icon === "function" ? icon(args, result, tool) : icon;
	}

	static CreateToolCard(doc, tool) {
		const args = Ares.ParseToolJson(tool.arguments) ?? {};
		const result = Ares.ParseToolJson(tool.result);
		const view = Ares.TOOL_VIEWS[tool.name];
		const body = Ares.CreateToolBody(doc, tool, view, args, result);

		const isList = !!body?.querySelector(":scope > .ares-tool-row ~ .ares-tool-row, :scope > .ares-tool-table");

		const card = doc.createElement(isList ? "details" : "div");
		card.className = view?.wide ? "ares-tool ares-tool-wide" : "ares-tool";
		card.dataset.tool = tool.name;

		const header = doc.createElement(isList ? "summary" : "div");
		header.className = "ares-tool-header";

		const icon = doc.createElement("span");
		icon.className = "ares-tool-icon";
		const iconUrl = Ares.ToolIcon(tool.name, args, result, tool);
		if (iconUrl) icon.style.maskImage = `url(${iconUrl})`;

		const title = doc.createElement("span");
		title.className = "ares-tool-title";
		title.textContent = Ares.ToolLabel(tool.name, args, result, tool);

		const target = doc.createElement("span");
		target.className = "ares-tool-target";
		target.textContent = view?.target(args, result) ?? "";
		target.title = view?.tooltip?.(args, result) || target.textContent;

		//a view may put something of its result in place of the icon and the title, such as the one entry a search found
		const heading = result && !result.error ? view?.heading?.(doc, args, result) : null;
		header.append(...(heading ? [heading] : [icon, title]), target);

		card.appendChild(header);
		if (body) card.appendChild(body);
		return card;
	}

	//null for a call that waits for the user, which has no result yet, and for one with nothing to show under its header
	static CreateToolBody(doc, tool, view, args, result) {
		if (tool.result === null || tool.result === undefined) return null;

		const body = doc.createElement("div");
		body.className = "ares-tool-body";

		if (result?.error) {
			const row = Ares.CreateToolRow(doc, "var(--clr-error)", result.stopped ? "Stopped" : result.denied ? "Denied" : result.errorcode > 0 ? `Error code ${result.errorcode}` : "Error", result.error);
			row.classList.add("ares-tool-error");
			body.appendChild(row);
		}
		else {
			view?.render(doc, body, args, result, tool);
		}

		if (!body.childElementCount && !view?.oneLine?.(result)) {
			const raw = doc.createElement("pre");
			raw.className = "ares-tool-raw";
			raw.textContent = tool.result;
			body.appendChild(raw);
		}

		return body.childElementCount ? body : null;
	}

	static CreateToolRow(doc, color, label, value, detail = null) {
		const row = doc.createElement("div");
		row.className = "ares-tool-row";

		const dot = doc.createElement("span");
		dot.className = "ares-tool-dot";
		if (color) {
			dot.style.backgroundColor = color;
			dot.style.boxShadow = `color-mix(in srgb, ${color} 50%, light-dark(#000, transparent)) 0 0 0 1px inset`;
		}

		const name = doc.createElement("span");
		name.className = "ares-tool-label";
		name.textContent = label;

		const text = doc.createElement("span");
		text.className = "ares-tool-value";
		text.textContent = value;

		//rows share one grid, so each keeps all four cells
		const extra = doc.createElement("span");
		extra.className = "ares-tool-detail";
		extra.textContent = detail ?? "";

		row.append(dot, name, text, extra);
		return row;
	}

	static CreateToolNote(doc, text, className = "") {
		const note = doc.createElement("div");
		note.className = `ares-tool-note ${className}`.trim();
		note.textContent = text;
		return note;
	}

	//a table that scrolls inside the card, with its header in view
	static CreateToolTable(doc, columns, rows) {
		const scroll = doc.createElement("div");
		scroll.className = "ares-tool-table";

		const table = doc.createElement("table");
		const header = table.createTHead().insertRow();
		for (const column of columns) {
			const cell = doc.createElement("th");
			cell.textContent = column;
			header.appendChild(cell);
		}

		const entries = table.createTBody();
		for (const row of rows) {
			const line = entries.insertRow();
			for (const value of row) {
				line.insertCell().textContent = value;
			}
		}

		scroll.appendChild(table);
		return scroll;
	}

	static RenderHostRows(doc, body, hosts, result, Status) {
		if (!Array.isArray(result)) return;

		result.forEach((value, i)=> {
			const status = Status(value);
			if (status) {
				body.appendChild(Ares.CreateToolRow(doc, status.color, hosts[i] || `Host ${i + 1}`, status.text));
			}
		});
	}

	static PingStatus(value) {
		if (typeof value !== "number") return null;
		if (value >= 0) return {color:UI.PingColor_LightDark(value), text:`${value} ms`};

		return value === -1
			? {color:"var(--clr-error)", text:"No reply"}
			: {color:"var(--clr-orange)", text:"Error"};
	}

	static MacStatus(value) {
		if (typeof value !== "string") return null;
		return {color:null, text:value === "not found" ? "Not found" : value};
	}

	static ArpStatus(value) {
		if (typeof value !== "string") return null;
		if (value === "0") return {color:UI.PingColor_LightDark(0), text:"Answered"};
		return {color:value === "Unreachable" ? "var(--clr-error)" : "var(--clr-orange)", text:value};
	}

	//defaults match the port scan window. A single port shows on its own
	static PortRange(args) {
		const from = String(args.from ?? 1);
		const to = String(args.to ?? 1023);
		return from === to ? from : `${from}\u2013${to}`;
	}

	//without an adapter, the adapters. With one, the hosts it found, and which device of the database each one is, when that was compared
	static RenderDiscoveryResult(doc, body, result) {
		if (Array.isArray(result?.adapters) && !Array.isArray(result.hosts)) {
			for (const adapter of result.adapters) {
				const count = typeof adapter.addresses === "number" ? `${adapter.addresses.toLocaleString()} addresses` : null;
				body.appendChild(Ares.CreateToolRow(doc, null, String(adapter.name ?? ""), String(adapter.address ?? ""), count));
			}
			if (!result.adapters.length) {
				body.appendChild(Ares.CreateToolNote(doc, "No network adapter with an IPv4 address"));
			}
			return;
		}

		if (!Array.isArray(result?.hosts)) return;

		const hosts = result.hosts;
		const compared = !result.devices;
		const known = hosts.filter(host=> host.device).length;

		if (hosts.length) {
			const columns = ["Address", "Name", "MAC address", "Manufacturer", "Services"];
			if (compared) {
				columns.push("Device");
			}

			body.appendChild(Ares.CreateToolTable(doc, columns, hosts.map(host=> {
				const row = [host.ip, host.name, host.mac, host.manufacturer, Array.isArray(host.services) ? host.services.join(", ") : host.services];
				//a device found by its MAC address has another IP address in the database
				if (compared) {
					row.push(host.device && `${host.device}${host.match === "mac" ? " (by MAC)" : ""}`);
				}
				return row.map(value=> String(value ?? ""));
			})));
		}

		//a long result loses its last hosts, see FitResult
		const total = typeof result.total === "number" ? result.total : hosts.length;
		const shown = hosts.length < total;
		const summary = !total ? ["No hosts found"] : [
			shown ? `${hosts.length.toLocaleString()} of ${total.toLocaleString()} hosts shown` : `${total.toLocaleString()} ${total === 1 ? "host" : "hosts"}`,
			compared ? `${(hosts.length - known).toLocaleString()}${shown ? " of them" : ""} not in the devices database` : null
		];
		body.appendChild(Ares.CreateToolNote(doc, summary.filter(Boolean).join(", ")));
	}

	static RenderPortScanResult(doc, body, args, result) {
		if (!Array.isArray(result)) return;

		for (const scan of result) {
			if (!Array.isArray(scan?.open)) continue;

			if (result.length > 1) {
				body.appendChild(Ares.CreateToolNote(doc, String(scan.host ?? ""), "ares-tool-host"));
			}

			//the port scan window keeps the service names, as "name<tab>description"
			for (const port of scan.open) {
				const [name, description] = String((typeof PortScan === "undefined" ? null : PortScan.PROTOCOL[port]) ?? "").split("\t");
				body.appendChild(Ares.CreateToolRow(doc, UI.PingColor_LightDark(0), String(port), name || "Open", description ?? null));
			}

			if (!scan.open.length) {
				body.appendChild(Ares.CreateToolNote(doc, `No open ports in ${Ares.PortRange(args)}`));
			}
		}
	}

	static RenderTraceResult(doc, body, result) {
		if (!Array.isArray(result)) return;

		for (const trace of result) {
			if (!Array.isArray(trace?.hops)) continue;

			if (result.length > 1) {
				body.appendChild(Ares.CreateToolNote(doc, String(trace.host ?? ""), "ares-tool-host"));
			}

			for (const hop of trace.hops) {
				if (hop.timedOut) {
					body.appendChild(Ares.CreateToolRow(doc, "var(--clr-error)", String(hop.hop), "Timed out"));
					continue;
				}

				const row = Ares.CreateToolRow(doc, UI.PingColor_LightDark(hop.roundtrip), String(hop.hop), String(hop.address ?? ""), `${hop.roundtrip} ms`);
				if (hop.hostname) {
					const name = doc.createElement("span");
					name.className = "ares-tool-hostname";
					name.textContent = hop.hostname;
					row.querySelector(".ares-tool-value").appendChild(name);
				}
				body.appendChild(row);
			}

			if (!trace.reached) {
				body.appendChild(Ares.CreateToolNote(doc, trace.hops.length ? "The destination did not reply" : "No hops replied"));
			}
		}
	}

	//the severity colors of each log's window
	static SYSLOG_COLORS = {Emergency:"rgb(208,32,168)", Alert:"var(--clr-critical)", Critical:"var(--clr-error)", Error:"var(--clr-orange)", Warning:"var(--clr-warning)", Notice:"rgb(38,186,158)", Informational:"rgb(32,148,240)", Debug:"rgb(128,148,168)"};
	static TRAP_COLORS   = {Critical:"var(--clr-critical)", Major:"var(--clr-error)", Minor:"var(--clr-orange)", Warning:"var(--clr-warning)", Indeterminate:"rgb(32,148,240)", Cleared:"rgb(112,192,48)"};
	static EVENT_COLORS  = {Critical:"var(--clr-critical)", Error:"var(--clr-error)", Warning:"var(--clr-warning)", Information:"rgb(32,148,240)", Verbose:"rgb(128,148,168)"};

	//the defaults match the tools: all devices, the newest 20
	static LogTarget(args) {
		return [
			args.device || "All devices",
			args.severity,
			args.search ? `"${args.search}"` : null,
			args.before ? `before ${args.before}` : null,
			`last ${args.limit ?? 20}`
		].filter(Boolean).join(" \u00b7 ");
	}

	static LogTime(time) {
		const date = new Date(time);
		if (isNaN(date)) return String(time ?? "");
		return date.toLocaleString(undefined, {month:"short", day:"numeric", hour:"2-digit", minute:"2-digit", second:"2-digit"});
	}

	//the trap, by name when the SNMP traps window knows it, and its first variables
	static TrapText(entry) {
		const OidName = oid=> (typeof SnmpTraps === "undefined" ? null : SnmpTraps.KNOWN_OIDS[oid]) ?? oid;
		const standard = ["1.3.6.1.2.1.1.3.0", "1.3.6.1.6.3.1.1.4.1.0"]; //sysUpTime.0 and snmpTrapOID.0 come with every v2c trap
		const variables = (Array.isArray(entry.variables) ? entry.variables : []).filter(variable=> !standard.includes(variable?.oid));
		const shown = variables.slice(0, 3).map(variable=> `${OidName(variable.oid)}=${variable.value}`);
		if (variables.length > shown.length) shown.push("\u2026");
		return [OidName(entry.oid), shown.join(", ")].filter(Boolean).join(" ");
	}

	//one row per entry, newest first: the time, the first line of the text, and the device
	static GOOD_COLOR = "rgb(112,192,48)";

	//green below 80%, then warning, and from 90% an error, like the issues scan's thresholds
	static LevelColor(percent) {
		return percent >= 90 ? "var(--clr-error)" : percent >= 80 ? "var(--clr-warning)" : Ares.GOOD_COLOR;
	}

	//one row a measure: ping per address, CPU, GPU, memory, each disk, disk activity, and a printer's or a switch's counters
	static RenderHistoryResult(doc, body, result) {
		if (!result || typeof result !== "object") return;

		for (const ping of Array.isArray(result.ping) ? result.ping : []) {
			const color = ping.availability >= 99 ? Ares.GOOD_COLOR : ping.availability >= 90 ? "var(--clr-warning)" : "var(--clr-error)";
			const rtt = typeof ping.rttAverage === "number" ? ` \u00b7 ${ping.rttAverage} ms average` : "";
			body.appendChild(Ares.CreateToolRow(doc, color, String(ping.host ?? ""), `${ping.availability}% replies${rtt}`, ping.lastReply ? `last reply ${ping.lastReply}` : null));
		}

		if (result.cpu) {
			body.appendChild(Ares.CreateToolRow(doc, Ares.LevelColor(result.cpu.last), "CPU", `${result.cpu.last}% \u00b7 ${result.cpu.average}% average \u00b7 ${result.cpu.max}% peak`, result.cpu.lastAt ?? null));
		}

		if (result.memory) {
			body.appendChild(Ares.CreateToolRow(doc, Ares.LevelColor(result.memory.lastPercent), "Memory", `${result.memory.lastPercent}% of ${result.memory.totalGB} GB \u00b7 ${result.memory.maxPercent}% peak`, result.memory.lastAt ?? null));
		}

		if (result.gpu) {
			body.appendChild(Ares.CreateToolRow(doc, Ares.LevelColor(result.gpu.last), "GPU", `${result.gpu.last}% \u00b7 ${result.gpu.average}% average \u00b7 ${result.gpu.max}% peak`, result.gpu.lastAt ?? null));
		}

		for (const disk of Array.isArray(result.disks) ? result.disks : []) {
			const trend = typeof disk.daysUntilFull === "number"
				? `full in ${disk.daysUntilFull} days` : disk.gbPerDay === 0
				? "steady" : typeof disk.gbPerDay === "number"
				? `${disk.gbPerDay > 0 ? "+" : ""}${disk.gbPerDay} GB a day` : null;
			body.appendChild(Ares.CreateToolRow(doc, Ares.LevelColor(disk.percent), String(disk.drive ?? ""), `${disk.percent}% of ${disk.totalGB} GB`, trend));
		}

		if (result.diskIo) {
			body.appendChild(Ares.CreateToolRow(doc, Ares.LevelColor(result.diskIo.last), "Disk activity", `${result.diskIo.last}% \u00b7 ${result.diskIo.average}% average \u00b7 ${result.diskIo.max}% peak`, result.diskIo.lastAt ?? null));
		}

		if (result.printer) {
			const pages = typeof result.printer.pages === "number" ? `${result.printer.pages} pages` : `counter ${result.printer.counter}`;
			body.appendChild(Ares.CreateToolRow(doc, null, "Printed", pages, typeof result.printer.perDay === "number" ? `${result.printer.perDay} a day` : null));
		}

		if (result.network) {
			const traffic = [typeof result.network.trafficGB === "number" ? `${result.network.trafficGB} GB` : null, typeof result.network.errors === "number" ? `${result.network.errors} errors` : null].filter(Boolean).join(" \u00b7 ");
			body.appendChild(Ares.CreateToolRow(doc, null, "Traffic", traffic || "No change", typeof result.network.topologyChanges === "number" ? `${result.network.topologyChanges} topology changes` : null));
		}

		if (result.message) body.appendChild(Ares.CreateToolNote(doc, result.message));
	}

	static RenderLastSeenResult(doc, body, result) {
		if (!result || typeof result !== "object") return;

		const rows = Array.isArray(result.addresses)
			? result.addresses.map(address=> [address.host, address]) : Array.isArray(result.devices)
			? result.devices.map(device=> [device.device, device]) : [];

		for (const [label, seen] of rows) {
			const color = !seen.ago ? "rgb(128,148,168)" : /\bdays? ago$/.test(seen.ago) ? "var(--clr-warning)" : Ares.GOOD_COLOR;
			body.appendChild(Ares.CreateToolRow(doc, color, String(label ?? ""), seen.ago ?? "never", seen.ago ? seen.lastSeen : null));
		}

		if (result.message) {
			body.appendChild(Ares.CreateToolNote(doc, result.message));
		}
		else if (result.total > rows.length) {
			body.appendChild(Ares.CreateToolNote(doc, `The oldest ${rows.length} of ${result.total} devices`));
		}
	}

	static RenderWatchdogResult(doc, body, result) {
		if (!Array.isArray(result?.monitors)) return;

		for (const monitor of result.monitors) {
			const status = String(monitor.status ?? "");
			const color = monitor.enabled === false || status === "not checked yet"
				? "rgb(128,148,168)" : status.startsWith("up") || status === "valid certificate"
				? Ares.GOOD_COLOR : status.includes("expires")
				? "var(--clr-warning)" : "var(--clr-error)";

			const uptime = typeof monitor.uptime === "number" ? `${monitor.uptime}% up` : null;
			const outages = monitor.outages > 0 ? `${monitor.outages} outage${monitor.outages === 1 ? "" : "s"}` : null;
			const row = Ares.CreateToolRow(doc, color, String(monitor.name ?? ""), monitor.enabled === false ? `${status}, disabled` : status, [uptime, outages].filter(Boolean).join(" \u00b7 ") || null);
			row.querySelector(".ares-tool-label").title = String(monitor.target ?? "");
			body.appendChild(row);
		}

		if (result.message) {
			body.appendChild(Ares.CreateToolNote(doc, result.message));
		}
		else if (result.total > result.monitors.length) {
			body.appendChild(Ares.CreateToolNote(doc, `Showing ${result.monitors.length} of ${result.total} monitors`));
		}
	}

	static ISSUE_COLORS = {critical:"var(--clr-critical)", error:"var(--clr-error)", warning:"var(--clr-warning)", info:"rgb(32,148,240)"};

	static RenderIssuesResult(doc, body, result) {
		if (!result || typeof result !== "object") return;

		for (const issue of Array.isArray(result.issues) ? result.issues : []) {
			const row = Ares.CreateToolRow(doc, Ares.ISSUE_COLORS[issue.severity] ?? "rgb(128,148,168)", String(issue.entry || issue.identifier || ""), String(issue.issue ?? ""), issue.category ?? null);
			row.querySelector(".ares-tool-dot").title = issue.severity ?? "";
			body.appendChild(row);
		}

		const note = result.message
			?? (!result.issues?.length ? "No issues found"
			: result.total > result.issues.length ? `Showing ${result.issues.length} of ${result.total} issues` : null);
		if (note) body.appendChild(Ares.CreateToolNote(doc, result.scanning && !result.message ? `${note}, a scan is running` : note));
	}

	static RenderChangeResult(doc, body, result) {
		if (!Array.isArray(result?.changes)) return;

		for (const change of result.changes) {
			const what = change.removed ? `${change.from ?? ""} (removed)`
				: change.from === undefined || change.from === null ? `${change.to ?? ""} (added)`
				: `${change.from} \u2192 ${change.to ?? ""}`;
			body.appendChild(Ares.CreateToolRow(doc, null, String(change.attribute ?? ""), what, [change.at, change.by].filter(Boolean).join(" \u00b7 ") || null));
		}

		if (result.message) {
			body.appendChild(Ares.CreateToolNote(doc, result.message));
		}
		else if (result.total > result.changes.length) {
			body.appendChild(Ares.CreateToolNote(doc, `The newest ${result.changes.length} of ${result.total} changes`));
		}
	}

	//one row a zone or a DHCP range: its name, its range as entered, then its detail, and its first and last addresses when they differ from it
	static RenderRangeResult(doc, body, entries, result, Color = ()=> null, Detail = ()=> null) {
		if (!Array.isArray(entries)) return;

		for (const entry of entries) {
			const asEntered = String(entry.network ?? "");
			const range = entry.range && entry.range.replace(/\s/g, "") !== asEntered.replace(/\s/g, "") ? entry.range : null;
			const detail = [Detail(entry), range].filter(Boolean).join(" \u00b7 ");
			const row = Ares.CreateToolRow(doc, Color(entry), String(entry.name ?? ""), asEntered, detail || null);
			row.querySelector(".ares-tool-detail").title = detail;
			body.appendChild(row);
		}

		if (result.message) {
			body.appendChild(Ares.CreateToolNote(doc, result.message));
		}
		else if (result.total > entries.length) {
			body.appendChild(Ares.CreateToolNote(doc, `Showing ${entries.length} of ${result.total}`));
		}
	}

	static RenderLogResult(doc, body, result, colors, Text) {
		if (!Array.isArray(result?.entries)) return;

		for (const entry of result.entries) {
			const row = Ares.CreateToolRow(doc, colors[entry.severity] ?? "rgb(128,148,168)", Ares.LogTime(entry.time), String(Text(entry) ?? "").split("\n")[0], entry.device ?? null);
			row.querySelector(".ares-tool-dot").title = entry.severity ?? "";
			body.appendChild(row);
		}

		if (!result.entries.length) {
			body.appendChild(Ares.CreateToolNote(doc, "No entries found"));
		}
		else if (result.more) {
			body.appendChild(Ares.CreateToolNote(doc, `The newest ${result.entries.length}, there are older entries`));
		}
	}

	static DatabaseTarget(args, all) {
		return [args.keyword ? `"${args.keyword}"` : all, args.type, args.attributes].filter(Boolean).join(" \u00b7 ");
	}

	static DeviceLabel(attributes) {
		return attributes.name || attributes.hostname || attributes.ip;
	}

	static UserLabel(attributes) {
		return [attributes["first name"], attributes["last name"]].filter(Boolean).join(" ") || attributes.username || attributes["e-mail"];
	}

	static DeviceIcon(type) {
		return LOADER.deviceIcons[type] ?? "mono/gear.svg";
	}

	static UserIcon(type) {
		return LOADER.userIcons[type] ?? "mono/user.svg";
	}

	//An entry's type icon, as in its list, which opens the entry: Icon maps a type to its icon, Open opens an entry by its file.
	static CreateEntryIcon(doc, entry, label, Icon, Open) {
		const icon = doc.createElement("span");
		icon.className = "ares-tool-entry";
		icon.style.maskImage = `url(${Icon(String(entry.attributes?.type ?? "").trim().toLowerCase())})`;

		if (typeof entry.file === "string" && entry.file.length > 0) {
			icon.setAttribute("role", "button");
			icon.tabIndex = 0;
			icon.title = `Open ${label}`;
			icon.onclick = ()=> Open(entry.file);
			icon.onkeydown = event=> {
				if (event.key !== "Enter" && event.key !== " ") return;
				event.preventDefault();
				Open(entry.file);
			};
		}
		return icon;
	}

	//The one entry a search found takes the place of the card's icon and title, as its type's icon. Null for none or more.
	static DatabaseHeading(doc, result, Label, Icon, Open) {
		if (!Array.isArray(result?.entries) || result.entries.length !== 1) return null;
		const entry = result.entries[0];
		return Ares.CreateEntryIcon(doc, entry, Label(entry.attributes ?? {}) || entry.file, Icon, Open);
	}

	//one entry shows its name, which expands to all its attributes; its icon is in the card's header. More show a row each,
	//with its icon, the attributes asked for, or the list window's default columns.
	static RenderDatabaseResult(doc, body, args, result, Label, columns, Icon, Open) {
		if (!Array.isArray(result?.entries)) return;

		if (result.entries.length === 1) {
			const entry = result.entries[0];
			const attributes = entry.attributes ?? {};
			body.classList.add("ares-tool-single");

			const details = doc.createElement("details");
			details.className = "ares-tool-attributes";

			const summary = doc.createElement("summary");
			summary.className = "ares-tool-host";
			summary.textContent = Label(attributes) || entry.file;

			const list = doc.createElement("div");
			list.className = "ares-tool-attribute-list";
			for (const [name, value] of Object.entries(attributes)) {
				list.appendChild(Ares.CreateToolRow(doc, null, name, String(value)));
			}

			details.append(summary, list);
			body.appendChild(details);
		}
		else {
			const keys = args.attributes ? String(args.attributes).split(",").map(key=> key.trim().toLowerCase()).filter(Boolean) : columns;
			for (const entry of result.entries) {
				const attributes = entry.attributes ?? {};
				const label = Label(attributes) || entry.file;
				const values = keys.map(key=> attributes[key]).filter(value=> value && value !== label);
				const row = Ares.CreateToolRow(doc, null, label, values.join(" \u00b7 "));
				row.replaceChild(Ares.CreateEntryIcon(doc, entry, label, Icon, Open), row.firstChild); //in place of the status dot
				body.appendChild(row);
			}
		}

		if (!result.entries.length) {
			body.appendChild(Ares.CreateToolNote(doc, "No entries found"));
		}
		else if (result.total > result.entries.length) {
			body.appendChild(Ares.CreateToolNote(doc, `Showing ${result.entries.length} of ${result.total}`));
		}
	}

	static RenderNtpResult(doc, body, result) {
		if (!result?.transmit) return;

		body.appendChild(Ares.CreateToolRow(doc, null, "Time (UTC)", String(result.transmit)));
		body.appendChild(Ares.CreateToolRow(doc, null, "Local time", String(result.local ?? "")));
		body.appendChild(Ares.CreateToolRow(doc, null, "Round trip", `${result.roundtrip} ms`));
		if (typeof result.offset === "number") {
			body.appendChild(Ares.CreateToolRow(doc, null, "Clock offset", `${result.offset > 0 ? "+" : ""}${result.offset} ms`));
		}
	}

	//remote access cards take the whole width, and show where, then what: the command, or what a session call did
	//takeOver opens the window of a session's kind on it, a single command has none
	static RemoteView(label, icon, TakeOver = null) {
		return {
			label,
			icon,
			wide    : true,
			session : !!TakeOver,
			target  : args=> Ares.RemoteTarget(args, !!TakeOver),
			render  : (doc, body, args, result)=> Ares.RenderRemoteResult(doc, body, args, result, TakeOver)
		};
	}

	//The calls of one terminal session that follow each other, with nothing between them, share one card. A session's read returns the
	//output that came since the one before, so the card's output goes on where the last call's left off. A call that failed, or anything
	//else between them, splits the card. Null for a call that does not join.
	static SessionCallKey(tool) {
		if (!Ares.TOOL_VIEWS[tool.name]?.session) return null;
		const result = Ares.ParseToolJson(tool.result);
		if (!result || result.error || typeof result.output !== "string") return null;
		const session = result.session ?? Ares.ParseToolJson(tool.arguments)?.session;
		return session ? `${tool.name}:${session}` : null;
	}

	//One card for calls of a session, in order: where the first went, what the latest did, and the output of all of them, each call's
	//apart, with the latest's state and buttons. Its tooltip says what each call did
	static CreateSessionCard(doc, calls) {
		const parsed = calls.map(call=> ({args:Ares.ParseToolJson(call.arguments) ?? {}, result:Ares.ParseToolJson(call.result) ?? {}}));
		const first = parsed[0].args, latest = parsed.at(-1);
		const args = {...latest.args, device:first.device ?? latest.args.device, host:first.host ?? latest.args.host, port:first.port ?? latest.args.port};
		const outputs = parsed.map(call=> call.result.output);
		const result = {...latest.result, output:outputs.join(""), outputs:calls.length > 1 ? outputs : undefined};

		const card = Ares.CreateToolCard(doc, {...calls.at(-1), arguments:JSON.stringify(args), result:JSON.stringify(result)});
		const target = card.querySelector(":scope > .ares-tool-header > .ares-tool-target");
		if (target) target.title = parsed.map(call=> Ares.RemoteTarget(call.args, true)).join("\n");

		//whether the user scrolled back from the end of the output, which stays so when the next call joins
		const output = card.querySelector(".ares-tool-output");
		output?.addEventListener("scroll", ()=> output._scrolledBack = output.scrollTop + output.clientHeight < output.scrollHeight - 2, {passive:true});

		card._sessionCalls = calls;
		card._sessionKey = Ares.SessionCallKey(calls[0]);
		return card;
	}

	//Joins a call to the card right before it when both are of the same session, in place of a card of its own. The output shows its end,
	//where the new output is, unless the user scrolled back in it
	static JoinSessionCard(doc, previous, tool) {
		const key = Ares.SessionCallKey(tool);
		if (!key || !previous?._sessionCalls || previous._sessionKey !== key) return false;

		const oldOutput = previous.querySelector(".ares-tool-output");
		const kept = oldOutput?._scrolledBack ? oldOutput.scrollTop : null;
		const focused = previous.contains(doc.activeElement) ? doc.activeElement.dataset?.action : undefined;

		const card = Ares.CreateSessionCard(doc, [...previous._sessionCalls, tool]);
		previous.replaceWith(card);

		const output = card.querySelector(".ares-tool-output");
		if (output) output.scrollTop = kept ?? output.scrollHeight;
		if (focused) card.querySelector(`button[data-action="${focused}"]`)?.focus({preventScroll:true});
		return true;
	}

	static DESKTOP_PROTOCOLS = {
		rdp      : {label:"RDP",      icon:"mono/rdp.svg"},
		vnc      : {label:"VNC",      icon:"mono/vnc.svg"},
		rustdesk : {label:"RustDesk", icon:"mono/rustdesk.svg"}
	};

	//A remote desktop call's protocol: its session's, which the result names, or the call's kind, which the server tells
	//from before the user is asked, or the one an open call asks for. Results saved before they named it say it in what was done.
	//Null when the call does not tell.
	static DesktopKind(args, result, tool = null) {
		const kind = String(result?.kind ?? tool?.kind ?? args?.protocol ?? "").toLowerCase();
		if (kind in Ares.DESKTOP_PROTOCOLS) return kind;
		const match = /\b(RDP|VNC|RustDesk)\b/.exec(result?.done ?? "");
		return match ? match[1].toLowerCase() : null;
	}

	//the session, then what the call did, in the screenshot's pixels. The protocol is the card's title.
	//An open call names its session once it has one. Several actions are a line each while the user is asked, and in one line after,
	//which starts with how many they are, as it may be cut short
	static DesktopTarget(args, result = null) {
		const session = args.session ?? result?.session;
		const next = Array.isArray(args.then) ? args.then.filter(action=> action && typeof action === "object") : [];
		if (next.length === 0) return [session, Ares.DesktopAction(args)].filter(Boolean).join(" \u00b7 ");

		const actions = [args, ...next].map(Ares.DesktopAction);
		return result
			? [session, `${actions.length} actions: ${actions.join(" \u2192 ")}`].filter(Boolean).join(" \u00b7 ")
			: [[session, `${actions.length} actions`].filter(Boolean).join(" \u00b7 "), ...actions.map((action, i)=> `${i + 1}. ${action}`)].join("\n");
	}

	//a line break in the text presses Enter, so it shows
	static DesktopAction(args) {
		const at = args.x !== undefined && args.y !== undefined ? ` at ${args.x}, ${args.y}` : "";
		const text = String(args.text ?? "").replace(/\r\n|\r|\n/g, "\u23ce");
		const what = {
			open         : `Open ${args.device ?? args.host ?? ""}${args.credential ? ` with credential ${args.credential}` : ""}`,
			move         : `Move${at}`,
			left_click   : `Click${at}`,
			double_click : `Double-click${at}`,
			right_click  : `Right-click${at}`,
			drag         : `Drag from ${args.x ?? ""}, ${args.y ?? ""} to ${args.to_x ?? ""}, ${args.to_y ?? ""}`,
			scroll       : `Scroll ${args.direction ?? ""} ${args.amount ?? ""}${at}`,
			keys         : `Press ${args.keys ?? ""}`,
			type         : `Type "${text}"`,
			paste        : `Paste "${text}"`
		}[args.action] ?? "Screenshot";
		return what.replace(/\s+/g, " ").trim();
	}

	//A remote desktop card is one line, its header, which says what was done in its tooltip. The screenshot's size goes under
	//its picture, which shows while this window has it: the history does not keep it
	//An action that changed nothing on the screen probably missed, which a note says, as it does when the last ones of several did not run.
	static RenderDesktopResult(doc, body, result, preview) {
		if (result?.screen === "unchanged") body.appendChild(Ares.CreateToolNote(doc, "The screen did not change"));
		if (result?.notRun > 0) body.appendChild(Ares.CreateToolNote(doc, `The screen may have changed, so the last ${result.notRun === 1 ? "action" : `${result.notRun} actions`} did not run`));
		if (!preview || !result?.screenshot) return;
		const note = Ares.CreateToolNote(doc, `Screenshot, ${result.screenshot.width} \u00d7 ${result.screenshot.height}`);
		note.title = "Screenshots are not saved in the history";
		body.appendChild(note);
	}

	static RemoteTarget(args, session) {
		const what = !session
			? `$ ${args.command ?? ""}` : args.input
			? `$ ${args.input}` : args.interrupt
			? "Ctrl+C" : args.close
			? "Close" : args.session
			? "Read output" : "Open";

		//the vault credential it logs in with, in place of the device's saved login. A call to an open session logs in with nothing
		const credential = args.credential && !args.session ? `credential ${args.credential}` : null;
		return [args.device || args.host || args.port, credential, what].filter(Boolean).join(" \u00b7 ");
	}

	//The calls of a session card, each one's output apart: the line an output ends in, unfinished, mostly the shell's prompt, starts the
	//next one's, which goes on with the command it ran. Outputs of nothing are left out.
	static SessionSections(outputs) {
		const sections = [];
		let carried = "";
		outputs.forEach((output, index)=> {
			let text = carried + (typeof output === "string" ? output : "");
			carried = "";
			if (index < outputs.length - 1) {
				const end = Math.max(text.lastIndexOf("\n"), text.lastIndexOf("\r")) + 1;
				carried = text.slice(end);
				text = text.slice(0, end);
			}
			text = text.replace(/^[\r\n]+/, "").replace(/\s+$/, "");
			if (text) sections.push(text);
		});
		return sections;
	}

	static RenderRemoteResult(doc, body, args, result, TakeOver) {
		const session = !!TakeOver;
		if (typeof result?.output !== "string") return;

		const output = result.output.replace(/\s+$/, "");
		if (output) {
			const pre = doc.createElement("pre");
			pre.className = "ares-tool-output";

			const sections = Array.isArray(result.outputs) ? Ares.SessionSections(result.outputs) : [];
			if (sections.length > 1) {
				//as wide as the longest line, for the lines between the calls to go across where it scrolls
				const box = doc.createElement("span");
				box.className = "ares-tool-sections";
				for (const text of sections) {
					const section = doc.createElement("span");
					section.className = "ares-tool-section";
					section.textContent = text;
					box.appendChild(section);
				}
				pre.appendChild(box);
			}
			else {
				pre.textContent = output;
			}

			body.appendChild(pre);
		}

		const state = session
			? result.closed ? "Closed" : result.running ? "Still running" : null
			: result.timedOut ? "Timed out" : typeof result.exitCode === "number" ? `Exit code ${result.exitCode}` : null;

			const note = Ares.CreateToolNote(doc, state ?? "");
		note.hidden = !state;

		if (!session || result.closed) {
			body.appendChild(note);
			//the session's earlier cards lose their buttons too
			if (session && result.session) {
				queueMicrotask(()=> Ares.ApplySessionStateToAll(doc, result.session, "closed"));
			}
			return;
		}

		//the state and the buttons share a line
		const footer = doc.createElement("div");
		footer.className = "ares-tool-footer";
		const actions = doc.createElement("div");
		actions.className = "ares-tool-actions";
		actions.dataset.session = result.session;
		footer.append(note, actions);
		body.appendChild(footer);

		const AddButton = (text, action, onclick)=> {
			const button = doc.createElement("button");
			button.type = "button";
			button.textContent = text;
			button.dataset.action = action;
			button.onclick = onclick;
			actions.appendChild(button);
			return button;
		};

		//the session stays open and shared, so it can still be closed from here. Only its newest card shows the buttons
		AddButton("Take over", "takeover", ()=> {
			TakeOver(result.session, args);
			Ares.ApplySessionStateToAll(doc, result.session, "takenover");
		});

		const close = AddButton("Close", "close", async ()=> {
			close.disabled = true;
			try {
				const response = await fetch(`ares/session/close?id=${encodeURIComponent(result.session)}`, {method:"POST"});
				if (response.status !== 200) LOADER.HttpErrorHandler(response.status);
				const json = await response.json();
				if (json.error) throw new Error(json.error);
				Ares.ApplySessionStateToAll(doc, result.session, "closed"); //closed now, or already
			}
			catch (ex) {
				close.disabled = false;
				note.textContent = `Unable to close the session: ${ex.message ?? ex}`;
				note.hidden = false;
			}
		});

		//a session A.R.E.S. reused may be in a window already, or be one the user opened there
		if (result.window) {
			Ares.ApplySessionState(actions, "window");
		}
		else if (result.takenOver) {
			Ares.ApplySessionState(actions, "takenover");
		}

		//once the card is in the chat, which follows its rendering
		queueMicrotask(()=> Ares.ShowNewestSessionActions(actions));
	}

	//a session's buttons show on its newest card in the chat only: the same buttons on every card of the session add nothing
	static ShowNewestSessionActions(actions) {
		if (!actions.isConnected) return;
		const chat = actions.closest(".ares-box") ?? actions.ownerDocument;
		const cards = Array.from(chat.querySelectorAll(".ares-tool-actions[data-session]")).filter(other=> other.dataset.session === actions.dataset.session);
		cards.forEach((other, i)=> other.hidden = i < cards.length - 1);
	}

	static ApplySessionStateToAll(doc, session, state) {
		for (const actions of doc.querySelectorAll(".ares-tool-actions[data-session]")) {
			if (actions.dataset.session === session) {
				Ares.ApplySessionState(actions, state);
			}
		}
	}

	//once, when a conversation is shown: its session cards learn whether their sessions are still open
	//a closed session loses its buttons, one in a window can not be taken over again: one window at a time
	async CheckSessions() {
		const cards = Array.from(this.chatBox.querySelectorAll(".ares-response:not(.ares-response-others) .ares-tool-actions[data-session]"));
		const ids = [...new Set(cards.map(actions=> actions.dataset.session))];
		if (!ids.length) return;

		try {
			const response = await fetch(`ares/session/state?ids=${encodeURIComponent(ids.join(","))}`, {cache:"no-store"});
			if (response.status !== 200) return;
			const states = await response.json();
			if (states.error) return;

			for (const actions of cards) {
				if (actions.isConnected) {
					Ares.ApplySessionState(actions, states[actions.dataset.session] ?? "closed");
				}
			}
		}
		catch {}
	}

	//window is a session the user opened in their own window, which A.R.E.S. used: it has nothing to take over, and closing it
	//from here closes the window's connection, as for one taken over
	static ApplySessionState(actions, state) {
		if (state === "open") return;

		const note = actions.previousElementSibling;
		if (note?.classList.contains("ares-tool-note")) {
			note.textContent = {closed:"Closed", window:"In your window"}[state] ?? "Taken over";
			note.hidden = false;
		}

		if (state === "closed") {
			actions.remove();
		}
		else {
			const takeOver = actions.querySelector('[data-action="takeover"]');
			if (takeOver) {
				takeOver.disabled = true;
				takeOver.hidden = state === "window";
			}
		}
	}

	static SnmpTarget(operation, args) {
		return [args.target, `${operation} ${args.oid ?? ""}`.trim(), args.profile ? `profile ${args.profile}` : null].filter(Boolean).join(" \u00b7 ");
	}

	static RenderSnmpResult(doc, body, result) {
		if (!Array.isArray(result?.variables)) return;

		for (const variable of result.variables) {
			body.appendChild(Ares.CreateToolRow(doc, null, String(variable?.oid ?? ""), String(variable?.value ?? ""), variable?.type ?? null));
		}

		if (!result.variables.length) {
			body.appendChild(Ares.CreateToolNote(doc, "No values returned"));
		}
		else if (result.total > result.variables.length) {
			body.appendChild(Ares.CreateToolNote(doc, `Showing ${result.variables.length} of ${result.total} values`));
		}
	}

	//its rows, which the model does not read, with the first of them shown and all of them in the files
	static RenderReportResult(doc, body, result, report) {
		if (!Array.isArray(report?.columns) || !Array.isArray(report?.rows)) return;

		const columns = report.columns.map(String);
		const rows = report.rows.map(row=> columns.map((_, i)=> String(row?.[i] ?? "")));

		const block = Ares.CreateDownloadBlock(doc, "Download report", Ares.TABLE_FORMATS, format=> Ares.SaveTable(doc, String(report.title ?? ""), [columns, ...rows], 1, format));
		block.classList.add("ares-report");

		const count = doc.createElement("div");
		count.className = "ares-tool-note";
		const of = typeof result?.total === "number" ? ` of ${result.total.toLocaleString()} entries` : rows.length === 1 ? " row" : " rows";
		const shown = rows.length > Ares.REPORT_PREVIEW ? `, the first ${Ares.REPORT_PREVIEW} shown` : "";
		count.textContent = rows.length.toLocaleString() + of + shown;

		block.prepend(count, Ares.CreateToolTable(doc, columns, rows.slice(0, Ares.REPORT_PREVIEW)));
		body.appendChild(block);
	}

	static RenderWmiResult(doc, body, result) {
		if (!Array.isArray(result?.columns) || !Array.isArray(result?.rows)) return;

		const HasValue = value=> value !== null && value !== undefined && value !== "";
		const columns = result.columns.map((name, i)=> ({name:String(name), i})).filter(column=> result.rows.some(row=> HasValue(row?.[column.i])));

		if (result.rows.length === 1) {
			for (const column of columns) {
				body.appendChild(Ares.CreateToolRow(doc, null, column.name, String(result.rows[0][column.i])));
			}
		}
		else if (columns.length) {
			body.appendChild(Ares.CreateToolTable(doc, columns.map(column=> column.name),
				result.rows.map(row=> columns.map(column=> HasValue(row?.[column.i]) ? String(row[column.i]) : ""))));
		}

		if (!result.rows.length) {
			body.appendChild(Ares.CreateToolNote(doc, "No objects found"));
		}
		else if (!columns.length) {
			body.appendChild(Ares.CreateToolNote(doc, "No values returned"));
		}
		else if (result.total > result.rows.length) {
			body.appendChild(Ares.CreateToolNote(doc, `Showing ${result.rows.length} of ${result.total} objects`));
		}
	}

	static RenderDnsResult(doc, body, result) {
		if (!result || typeof result !== "object") return;

		const RecordColor = type=> typeof DnsLookup === "undefined"
			? "var(--clr-accent)"
			: DnsLookup.RECORD_TYPES.find(entry=> entry[0] === type || entry[3] === type)?.[2] ?? "var(--clr-accent)";

			const RecordName = type=> typeof type === "number" && typeof DnsLookup !== "undefined"
			? DnsLookup.RECORD_TYPES.find(entry=> entry[3] === type)?.[0] ?? String(type)
			: String(type);

		if (result.replace) {
			body.appendChild(Ares.CreateToolNote(doc, `Resolved as ${result.replace}`));
		}

		//answers are {type, data, ttl}, {type, name, ttl} in earlier conversations, and from DNS over HTTPS {type, name, data, TTL}, where name is the owner
		const answers = Array.isArray(result.answer) ? result.answer : Array.isArray(result.Answer) ? result.Answer : null;
		if (!answers) return;

		for (const answer of answers) {
			//mDNS answers also name the device that responded
			const ttl = answer.ttl ?? answer.TTL;
			const detail = [answer.remote, ttl !== undefined ? `TTL ${ttl}` : null].filter(Boolean).join(" \u00b7 ");
			const row = Ares.CreateToolRow(doc, RecordColor(answer.type), RecordName(answer.type), String(answer.data ?? answer.name ?? ""), detail || null);
			row.classList.add("ares-tool-record");
			body.appendChild(row);
		}

		if (!answers.length) {
			body.appendChild(Ares.CreateToolNote(doc, "No records found"));
		}
	}

	static GetResponseText(response) {
		return Array.from(response.querySelectorAll('.ares-bubble:not(.ares-thinking):not([aria-busy="true"])'), bubble=> bubble._markdownText ?? "")
			.filter(text=> text.trim().length > 0).join("\n\n");
	}

	UpdateResponseButtons(response) {
		const button = response?.querySelector(":scope > .ares-speak");
		const copy = response?.querySelector(":scope > .ares-response-copy");
		const branch = response?.querySelector(":scope > .ares-response-branch");

		if (!button || !copy || !branch) return;

		const busy = !!response.querySelector('.ares-thinking, .ares-bubble[aria-busy="true"]');
		const supported = !!window.speechSynthesis && typeof window.SpeechSynthesisUtterance === "function";
		button.hidden = busy || Ares.GetSpeechSegments(response).length === 0;
		button.disabled = !supported;
		copy.hidden = busy || Ares.GetResponseText(response).length === 0;
		branch.hidden = busy || !response._branchRequestId;
		branch.disabled = !this.canUse || this.historyLoading;
	}

	static GetSpeechSegments(response) {
		const segments = [];
		const blocks = new Set(["DIV", "P", "H1", "H2", "H3", "H4", "H5", "H6", "UL", "OL", "LI", "BLOCKQUOTE", "PRE", "TABLE", "THEAD", "TBODY", "TFOOT", "TR"]);
		const Skip = element=> element.matches('.ares-error, button, input, script, style, [aria-hidden="true"]');
		const InlineText = node=> {
			if (node.nodeType === 3) return node.textContent;
			if (node.nodeType !== 1 || Skip(node)) return "";
			if (node.tagName === "BR") return "\n";
			return Array.from(node.childNodes, InlineText).join("") + (["TH", "TD"].includes(node.tagName) ? " ": "");
		};

		const Visit = element=> {
			if (element.tagName === "PRE") {
				segments.push({element, text:"See code block"});
				return;
			}

			if (element.classList.contains("ares-diagram")) {
				segments.push({element, text:element.classList.contains("ares-chart") ? "See chart" : "See diagram"});
				return;
			}

			let text = "";
			const Flush = ()=> {
				const content = text.replace(/\s+/g, " ").trim();
				if (content) segments.push({element, text:content});
				text = "";
			};

			for (const child of element.childNodes) {
				if (child.nodeType === 1 && Skip(child)) continue;
				if (child.nodeType === 1 && blocks.has(child.tagName)) {
					Flush();
					Visit(child);
				}
				else {
					text += InlineText(child);
				}
			}
			Flush();
		};

		for (const bubble of response.querySelectorAll('.ares-bubble:not([aria-busy="true"])')) {
			Visit(bubble);
		}

		return segments;
	}

	StartSpeech(response) {
		if (this.isClosed || !window.speechSynthesis || typeof window.SpeechSynthesisUtterance !== "function") return;

		const button = response.querySelector(":scope > .ares-speak");
		if (!button || button.disabled || button.hidden) return;

		if (this.speech?.response === response) {
			this.StopSpeech();
			return;
		}

		const segments = Ares.GetSpeechSegments(response);
		if (segments.length === 0) return;

		Ares.speechOwner?.StopSpeech();
		Ares.dictationOwner?.StopDictation(true); //or it types what it reads
		response.querySelector(":scope > .ares-speech-error")?.remove();
		let text = "";

		for (const segment of segments) {
			//segment.text = segment.text.replace(/Pro-test/g, "Protest");
			segment.text = segment.text.replace(/A\.R\.E\.S\./g, "Ares");

			if (text.length > 0) text += " ";
			segment.start = text.length;

			text += segment.text;
			if (!/[.!?]["'’”)\]]*$/.test(segment.text)) {
				text += ".";
			}
		}

		const state = {response, button, segments, text, index:0, offset:0, boundary:0, paused:false, utterance:null, synth:window.speechSynthesis};
		this.speech = state;

		Ares.speechOwner = this;

		button.setAttribute("aria-pressed", "true");
		button.setAttribute("aria-label", "Stop reading response");
		button.title = "Stop reading aloud";
		this.CreateSpeechMenu(state);

		const box = this.chatBox.getBoundingClientRect();
		const first = segments[0].element.getBoundingClientRect();
		this.chatBox.scrollTo({top:this.chatBox.scrollTop + first.top - box.top - 16, behavior:"smooth"});

		try {
			state.synth.resume();
			this.SpeakResponse(state);
		}
		catch {
			this.SpeechFailed(state);
		}
	}

	CreateSpeechMenu(state) {
		const doc = this.content.ownerDocument;
		const panel = doc.createElement("div");
		panel.className = "ares-speech-menu";
		panel.setAttribute("role", "region");
		panel.setAttribute("aria-label", "Read aloud controls");

		const status = doc.createElement("div");
		status.className = "ares-speech-status";
		status.setAttribute("role", "status");

		const controls = doc.createElement("div");
		controls.className = "ares-speech-actions";

		const AddButton = (icon, label, handler)=> {
			const button = doc.createElement("button");
			button.type = "button";
			button.className = `ares-speech-control ares-speech-${icon}`;
			button.setAttribute("aria-label", label);
			button.onclick = handler;
			controls.appendChild(button);
			return button;
		};

		state.playButton = AddButton("pause", "Pause", ()=> state.paused ? this.ResumeSpeech() : this.PauseSpeech());
		AddButton("stop", "Stop", ()=> this.StopSpeech());
		state.previousButton = AddButton("previous", "Previous section", ()=> this.SkipSpeech(-1));
		state.nextButton = AddButton("next", "Next section", ()=> this.SkipSpeech(1));

		controls.appendChild(status);
		panel.appendChild(controls);
		panel.appendChild(this.CreateSpeechVoiceSelector(state));

		const AddSlider = (name, key, min, max, step, Format)=> {
			const label = doc.createElement("label");
			label.className = "ares-speech-setting";

			const caption = doc.createElement("span");
			caption.textContent = name;

			const slider = doc.createElement("input");
			slider.type = "range";
			slider.min = min;
			slider.max = max;
			slider.step = step;
			slider.value = this.speechSettings[key];
			slider.setAttribute("aria-label", name);

			const value = doc.createElement("span");
			value.style.fontWeight = "600";

			const Update = ()=> {
				this.speechSettings[key] = Number(slider.value);
				value.textContent = Format(this.speechSettings[key]);
				slider.setAttribute("aria-valuetext", value.textContent);
			};

			Update();

			slider.oninput = Update;
			slider.onchange = ()=> {
				Update();
				this.RestartSpeech(state);
			};

			label.append(caption, slider, value);
			panel.appendChild(label);
		};

		AddSlider("Rate", "rate", .5, 2, .1, value=> `${value.toFixed(1)}×`);
		AddSlider("Volume", "volume", 0, 1, .05, value=> `${Math.round(value * 100)}%`);

		state.panel = panel;
		state.status = status;
		this.chatPane.appendChild(panel);
		this.UpdateSpeechMenu(state);
	}

	static SpeechVoiceId(voice) {
		return JSON.stringify([voice.voiceURI, voice.lang, voice.name]);
	}

	CreateSpeechVoiceSelector(state) {
		const doc = this.content.ownerDocument;

		const label = doc.createElement("label");
		label.className = "ares-speech-voice";

		const caption = doc.createElement("span");
		caption.textContent = "Voice";

		const select = doc.createElement("select");
		select.setAttribute("aria-label", "Voice");

		state.updateVoices = ()=> {
			if (this.speech !== state) return;
			const voices = state.synth.getVoices().filter(voice=> /^en(?:-|$)/i.test(voice.lang)).sort((a, b)=> a.lang.localeCompare(b.lang) || a.name.localeCompare(b.name));

			const AddOption = (text, value)=> {
				const option = doc.createElement("option");
				option.textContent = text;
				option.value = value;
				select.appendChild(option);
			};

			select.replaceChildren();
			AddOption("Browser default", "");
			for (const voice of voices) {
				AddOption(`${voice.name} (${voice.lang})${voice.default ? " - Default" : ""}`, Ares.SpeechVoiceId(voice));
			}

			if (voices.length > 0 && !voices.some(voice=> Ares.SpeechVoiceId(voice) === this.speechVoice)) {
				this.speechVoice = "";
			}

			select.value = voices.length > 0 ? this.speechVoice : "";
			select.disabled = voices.length === 0;
		};

		select.onchange = ()=> {
			if (this.speech !== state) return;
			this.speechVoice = select.value;
			this.RestartSpeech(state);
		};

		state.synth.addEventListener("voiceschanged", state.updateVoices);
		state.updateVoices();
		label.append(caption, select);
		return label;
	}

	UpdateSpeechMenu(state) {
		state.previousButton.disabled = state.index === 0;
		state.nextButton.disabled = state.index === state.segments.length - 1;

		const label = state.paused ? "Resume" : "Pause";
		if (state.playButton.getAttribute("aria-label") !== label) {
			state.playButton.classList.toggle("ares-speech-play", state.paused);
			state.playButton.classList.toggle("ares-speech-pause", !state.paused);
			state.playButton.setAttribute("aria-label", label);
		}

		const count = `${state.index + 1} / ${state.segments.length}`;
		const status = `${state.paused ? "Paused" : "Reading"}, section ${state.index + 1} of ${state.segments.length}`;
		if (state.status.textContent !== count) state.status.textContent = count;
		if (state.status.getAttribute("aria-label") !== status) state.status.setAttribute("aria-label", status);
	}

	HighlightSpeech(state, position) {
		while (state.index + 1 < state.segments.length && state.segments[state.index + 1].start <= position) state.index++;
		const element = state.segments[state.index].element;

		if (state.highlight !== element) {
			state.highlight?.classList.remove("ares-speaking");
			state.highlight = element;
			element.classList.add("ares-speaking");
		}

		this.UpdateSpeechMenu(state);
	}

	SpeakResponse(state) {
		if (this.speech !== state || state.paused) return;
		if (state.offset >= state.text.length || !state.response.isConnected) {
			this.StopSpeech(false);
			return;
		}

		const offset = state.offset;
		let end = Math.min(state.text.length, offset + 30000);
		if (end < state.text.length) {
			const space = state.text.lastIndexOf(" ", end);
			if (space > offset + 20000) end = space;
			if (/[\uD800-\uDBFF]/.test(state.text[end - 1])) end--;
		}

		const utterance = new window.SpeechSynthesisUtterance(state.text.slice(offset, end));
		Object.assign(utterance, this.speechSettings);
		const voice = state.synth.getVoices().find(candidate=> Ares.SpeechVoiceId(candidate) === this.speechVoice);
		if (voice) {
			utterance.voice = voice;
			utterance.lang = voice.lang;
		}

		state.utterance = utterance; //keep a reference while the browser is speaking
		state.boundary = offset;
		const IsCurrent = ()=> this.speech === state && state.utterance === utterance;
		utterance.onstart = ()=> {
			if (IsCurrent()) {
				this.HighlightSpeech(state, offset);
			}
		};

		utterance.onboundary = event=> {
			if (IsCurrent() && Number.isInteger(event.charIndex) && event.charIndex >= 0 && event.charIndex < utterance.text.length) {
				state.boundary = offset + event.charIndex;
				this.HighlightSpeech(state, state.boundary);
			}
		};

		utterance.onend = ()=> {
			if (!IsCurrent()) return;
			state.utterance = null;
			state.offset = state.boundary = end;
			if (end >= state.text.length) {
				this.StopSpeech(false);
			}
			else if (!state.paused) {
				 his.SpeakResponse(state);
			}
		};

		utterance.onerror = ()=> { if (IsCurrent()) this.SpeechFailed(state); };

		try {
			state.synth.speak(utterance);
		}
		catch {
			this.SpeechFailed(state);
		}
	}

	PauseSpeech() {
		const state = this.speech;
		if (!state || state.paused) return;

		state.paused = true;
		state.synth.pause();
		this.UpdateSpeechMenu(state);
	}

	ResumeSpeech() {
		const state = this.speech;
		if (!state || !state.paused) return;

		state.paused = false;
		state.synth.resume();

		if (!state.utterance) this.SpeakResponse(state);
		if (this.speech === state) this.UpdateSpeechMenu(state);
	}

	SkipSpeech(direction) {
		const state = this.speech;
		if (!state) return;

		const index = state.index + direction;
		if (index < 0 || index >= state.segments.length) return;

		state.index = index;
		state.boundary = state.segments[index].start;
		this.HighlightSpeech(state, state.boundary);
		this.RestartSpeech(state);
	}

	RestartSpeech(state) {
		if (this.speech !== state) return;

		state.offset = state.boundary;
		state.utterance = null; //ignore cancellation events from the old utterance
		state.synth.cancel();

		if (!state.paused) {
			state.synth.resume();
			this.SpeakResponse(state);
		}
	}

	StopSpeech(cancel = true) {
		const state = this.speech;
		if (!state) return;

		this.speech = null;
		if (Ares.speechOwner === this) Ares.speechOwner = null;
		state.synth.removeEventListener("voiceschanged", state.updateVoices);

		if (cancel) state.synth.cancel();
		state.highlight?.classList.remove("ares-speaking");
		state.button.setAttribute("aria-pressed", "false");
		state.button.setAttribute("aria-label", "Read response aloud");
		state.button.title = "Read aloud";

		const focusInput = state.panel.contains(state.panel.ownerDocument.activeElement);
		state.panel.remove();

		if (focusInput && !this.isClosed) this.input.focus({preventScroll:true});
	}

	SpeechFailed(state) {
		if (this.speech !== state) return;

		this.StopSpeech();

		const error = state.response.ownerDocument.createElement("div");
		error.className = "ares-error ares-speech-error";
		error.setAttribute("role", "alert");
		error.textContent = "Unable to read this response aloud. Check your browser's speech voices and audio settings.";

		state.response.insertBefore(error, state.button);
	}

	//owner is the window whose preview zooms a diagram. bareSvg draws SVG markup written outside a code block too, as a model's
	static RenderMarkdown(element, text, owner = null, bareSvg = true) {
		element._markdownText = text;
		element.classList.add("ares-markdown");

		//keep messages readable if either bundled dependency failed to load
		if (typeof marked === "undefined" || typeof DOMPurify === "undefined" || !DOMPurify.isSupported) {
			element.textContent = text;
			element.style.whiteSpace = "pre-wrap";
			return;
		}

		element.style.removeProperty("white-space");

		Ares.markdown ??= new marked.Marked({
			gfm:true,
			breaks:true,
			renderer: {
				html({text}) { return WIN.EscapeHtml(text); },
				image({href, text}) { return `<a href="${WIN.EscapeHtml(href)}">${WIN.EscapeHtml(text || "Image")}</a>`; }
			}
		});

		//the sanitizer drops a code block's language, so it is read from the tokens: one <pre> for each code token, in order
		const tokens = Ares.markdown.lexer(bareSvg ? Ares.FenceBareSvg(text) : text);
		const diagrams = [];
		Ares.markdown.walkTokens(tokens, token=> {
			if (token.type !== "code") return;

			//a closing fence that is still arriving is not part of the diagram
			const lang = /^(svg|chart)(?:\s|$)/i.exec(token.lang ?? "")?.[1].toLowerCase();
			diagrams.push(lang ? {lang, text:token.text.replace(/\n *`+$/, "")} : null);
		});

		const fragment = DOMPurify.sanitize(Ares.markdown.parser(tokens), {
			ALLOWED_TAGS: ["p", "br", "strong", "em", "del", "blockquote", "ul", "ol", "li", "pre", "code", "h1", "h2", "h3", "h4", "h5", "h6", "hr", "a", "table", "thead", "tbody", "tr", "th", "td", "input"],
			ALLOWED_ATTR: ["href", "title", "start", "align", "type", "checked", "disabled"],
			ALLOW_DATA_ATTR: false,
			ALLOW_ARIA_ATTR: false,
			RETURN_DOM_FRAGMENT: true
		});

		for (const link of fragment.querySelectorAll("a")) {
			const href = link.getAttribute("href");
			if (!href) continue;

			try {
				const url = new URL(href, element.ownerDocument.baseURI);
				if (!["http:", "https:", "mailto:"].includes(url.protocol)) throw new Error("Unsupported link");
				link.href = url.href;
				link.target = "_blank";
				link.rel = "noopener noreferrer";
			}
			catch {
				link.removeAttribute("href");
			}
		}

		for (const checkbox of fragment.querySelectorAll("input")) {
			checkbox.type = "checkbox";
			checkbox.disabled = true;
		}

		Ares.AddDiagrams(fragment, diagrams, element, owner);
		Ares.AddCodeCopyButtons(fragment);
		Ares.AddTableButtons(fragment);
		Ares.ReplaceContent(element, fragment);
		owner?.ObserveCharts(element);
	}

	//Replaces element's nodes with source's, around the diagrams that stay and the lists or quotes they are in: a chart taken out of
	//the document, even to be put back at once, plays again. An ares-diagram-place in source stands for the diagram in its _kept.
	static ReplaceContent(element, source) {
		let next = element.firstChild;
		const RemoveUntil = end=> {
			while (next !== end) {
				const node = next;
				next = node.nextSibling;
				node.remove();
			}
		};

		for (const node of Array.from(source.childNodes)) {
			const place = node._kept ? node : node.querySelector?.(".ares-diagram-place");
			let old = place?._kept;
			while (old && old.parentNode !== element) {
				old = old.parentNode;
			}

			if (old && old.tagName === node.tagName) {
				RemoveUntil(old);
				next = old.nextSibling;
				if (node !== place) {
					Ares.ReplaceContent(old, node);
				}
			}
			else {
				element.insertBefore(node, next);
			}
		}
		RemoveUntil(null);

		//a diagram that is now elsewhere, such as in a list, moves there
		for (const place of element.querySelectorAll(".ares-diagram-place")) {
			place.replaceWith(place._kept);
		}
	}

	//Some models, mostly small local ones, write an SVG as bare markup and not in an svg code block. The text is given back with each
	//such SVG outside code put in an svg code block, so it draws the same.
	static FenceBareSvg(text) {
		if (!/<svg\s/i.test(text)) return text;

		const result = [];
		let prose = [];
		let fence = null; //the closing line of the code block the scan is in

		for (const line of text.split("\n")) {
			if (fence) {
				result.push(line);
				if (fence.test(line)) fence = null;
				continue;
			}

			const open = /^\s*(`{3,}(?=[^`]*$)|~{3,})/.exec(line);
			if (!open) {
				prose.push(line);
				continue;
			}

			if (prose.length) {
				result.push(Ares.FenceBareSvgInProse(prose.join("\n")));
			}

			prose = [];
			result.push(line);
			fence = new RegExp(`^\\s*${open[1][0]}{${open[1].length},}\\s*$`);
		}

		if (prose.length) {
			result.push(Ares.FenceBareSvgInProse(prose.join("\n")));
		}
		return result.join("\n");
	}

	//Text with no code blocks. An SVG starts at an <svg tag with attributes, so not where the text names the element, and outside
	//inline code. It ends at its closing tag, or with the text while it is still open, such as while it streams.
	static FenceBareSvgInProse(text) {
		const spans = Array.from(text.matchAll(/(?<!`)(`+)(?!`)[\s\S]*?(?<!`)\1(?!`)/g), match=> [match.index, match.index + match[0].length]);
		const start = /<svg\s+[\w:-]+\s*=/gi;

		let result = "", from = 0;
		for (let match; (match = start.exec(text));) {
			if (spans.some(([first, last])=> match.index >= first && match.index < last)) continue;

			let end = Ares.SvgEnd(text, match.index);
			if (end < 0) end = text.length;

			const svg = text.slice(match.index, end);
			const fence = "`".repeat(Math.max(3, ...Array.from(svg.matchAll(/`+/g), run=> run[0].length + 1)));

			result += text.slice(from, match.index);
			if (result && !result.endsWith("\n")) {
				result += "\n";
			}

			result += `${fence}svg\n${svg}\n${fence}`;
			if (end < text.length && text[end] !== "\n") {
				result += "\n";
			}

			from = start.lastIndex = end;
		}

		return result + text.slice(from);
	}

	//the index just past the <svg> element that starts at from, or -1 while it is still open
	static SvgEnd(text, from) {
		const tags = /<(\/)?svg\b[^>]*?(\/)?>/gi;
		tags.lastIndex = from;
		for (let tag, depth = 0; (tag = tags.exec(text));) {
			depth += tag[1] ? -1 : tag[2] ? 0 : 1;
			if (depth <= 0) return tag.index + tag[0].length;
		}
		return -1;
	}

	//An SVG code block shows as the image it draws, or as code until it parses, such as while it streams. A diagram already drawn
	//in element is kept as the reply streams on, decoded, and zoomed when it is, so the fragment only takes its place. The browser
	//logs an error for each SVG it fails to parse, so one is parsed only once its <svg> element closes, and one that still fails is
	//not parsed again.
	//A chart code block shows as the chart its JSON describes, once it does. Diagrams has each code block's {lang, text}, in order,
	//or null for one that draws nothing.
	static AddDiagrams(fragment, diagrams, element, owner) {
		const blocks = fragment.querySelectorAll("pre");
		if (blocks.length !== diagrams.length) return;

		const drawn = Array.from(element.querySelectorAll(".ares-diagram"));
		diagrams.forEach((code, i)=> {
			if (code === null) return;

			const key = `${code.lang}:${code.text}`;
			const index = drawn.findIndex(block=> block._code === key);
			if (index >= 0) {
				const place = fragment.ownerDocument.createElement("div");
				place.className = "ares-diagram-place";
				place._kept = drawn.splice(0, index + 1).at(-1); //in order, so the same diagram twice keeps both
				blocks[i].replaceWith(place);
				return;
			}

			if (element._brokenDiagrams?.has(key)) return;

			const chart = code.lang === "chart";
			const start = chart ? -1 : code.text.search(/<svg\b/i);
			const source = chart ? Ares.ChartSvg(code.text) : start >= 0 && Ares.SvgEnd(code.text, start) >= 0 ? code.text : null;
			if (source === null) return; //a chart that is no chart yet, or an SVG still open

			const block = Ares.CreateDiagram(fragment.ownerDocument, source, owner, chart);
			if (!block) {
				(element._brokenDiagrams ??= new Set()).add(key);
				return;
			}

			block._code = key;
			blocks[i].replaceWith(block);
		});
	}

	//chart is a chart drawn here, which animates the first time it shows unless the user turned animations off
	static CreateDiagram(doc, source, owner, chart = false) {
		const diagram = Ares.ParseDiagram(source);
		if (!diagram) return null;

		const block = Ares.CreateDownloadBlock(doc, chart ? "Download chart" : "Download diagram", Ares.DIAGRAM_FORMATS, format=> Ares.DownloadDiagram(block, format));
		block.classList.add("ares-diagram");
		if (chart) {
			block.classList.add("ares-chart");
		}
		block._source = source;

		const image = doc.createElement("img");
		image.className = "ares-diagram-image";
		image.alt = diagram.title || (chart ? "Chart" : "Diagram");
		image.width = Math.round(diagram.width);
		image.height = Math.round(diagram.height);

		const motion = chart && owner && localStorage.getItem("animations") !== "false" && !window.matchMedia("(prefers-reduced-motion: reduce)").matches;
		if (motion) {
			image.src = Ares.DiagramUrl(diagram.root, Ares.CHART_MOTION + Ares.CHART_PAUSED);
			image.classList.add("ares-chart-pending");
			image._play = Ares.DiagramUrl(diagram.root, `${Ares.CHART_MOTION}/*${++Ares.chartPlays}*/`);
		}
		else {
			image.src = Ares.DiagramUrl(diagram.root);
		}

		if (owner) {
			image.tabIndex = 0;
			owner.AttachImagePreview(image);
		}

		block.prepend(image);
		return block;
	}

	//An SVG ready to show as an image: on the diagram background, with a viewBox, at its width in the viewBox's shape. Null when it does
	//not parse. An SVG in an <img> runs no scripts and loads nothing, so it needs no sanitizing.
	static ParseDiagram(source) {
		const SVG = "http://www.w3.org/2000/svg";
		if (!/<svg\b[^>]*\sxmlns\s*=/.test(source)) {
			source = source.replace(/<svg\b/, `<svg xmlns="${SVG}"`); //or it draws nothing
		}

		const svg = new DOMParser().parseFromString(source, "image/svg+xml");
		const root = svg.documentElement;
		if (root.namespaceURI !== SVG || root.localName !== "svg" || svg.querySelector("parsererror")) return null;

		const Length = name=> {
			const value = root.getAttribute(name)?.trim().replace(/px$/, "") ?? "";
			return /^\d+(\.\d+)?$/.test(value) ? Number(value) : 0;
		};

		let box = root.getAttribute("viewBox")?.trim().split(/[\s,]+/).map(Number) ?? [];
		if (box.length !== 4 || !box.every(Number.isFinite) || box[2] <= 0 || box[3] <= 0) {
			box = [0, 0, Length("width") || 300, Length("height") || 150];
			root.setAttribute("viewBox", box.join(" "));
		}

		const width = Length("width") || box[2];
		const height = width * box[3] / box[2];
		root.setAttribute("width", width);
		root.setAttribute("height", height);

		const background = svg.createElementNS(SVG, "rect");
		background.setAttribute("x", box[0]);
		background.setAttribute("y", box[1]);
		background.setAttribute("width", box[2]);
		background.setAttribute("height", box[3]);
		background.setAttribute("style", `fill:${Ares.DIAGRAM_BACKGROUND};stroke:none`); //over the SVG's own styles for rect
		root.prepend(background);

		const title = Array.from(root.children).find(child=> child.localName === "title")?.textContent.trim() ?? "";
		return {root, width, height, title};
	}

	//css styles a copy of the diagram, such as to animate a chart
	static DiagramUrl(root, css = null) {
		if (css) {
			root = root.cloneNode(true);
			const style = root.ownerDocument.createElementNS("http://www.w3.org/2000/svg", "style");
			style.textContent = css;
			root.prepend(style);
		}

		return `data:image/svg+xml;charset=utf-8,${encodeURIComponent(new XMLSerializer().serializeToString(root))}`;
	}

	static async DownloadDiagram(block, format) {
		const doc = block.ownerDocument;
		const diagram = Ares.ParseDiagram(block._source);
		const name = Ares.FileName(diagram.title, "diagram", format.extension);

		if (format.extension === "svg") {
			Ares.SaveBlob(doc, new Blob([new XMLSerializer().serializeToString(diagram.root)], {type:"image/svg+xml"}), name);
			return;
		}

		const scale = Ares.DIAGRAM_EDGE / Math.max(diagram.width, diagram.height);
		const canvas = doc.createElement("canvas");
		canvas.width = Math.round(diagram.width * scale);
		canvas.height = Math.round(diagram.height * scale);
		diagram.root.setAttribute("width", canvas.width);
		diagram.root.setAttribute("height", canvas.height);

		const image = doc.createElement("img");
		image.src = Ares.DiagramUrl(diagram.root);
		await image.decode();
		canvas.getContext("2d").drawImage(image, 0, 0, canvas.width, canvas.height);

		const blob = await new Promise(resolve=> canvas.toBlob(resolve, "image/png"));
		if (blob) Ares.SaveBlob(doc, blob, name);
	}

	//The chart a chart code block's JSON describes, or null while it is none, such as while it streams. It takes what small models
	//often write: a trailing comma, a number in quotes, one series as values with no series, a donut for a pie, or a pie's parts
	//each as a series of one value.
	static ParseChart(json) {
		let spec = null;
		for (const text of [json, json.replace(/,(\s*[\]}])/g, "$1")]) {
			try {
				spec = JSON.parse(text);
				break;
			}
			catch {}
		}
		if (spec === null || typeof spec !== "object" || Array.isArray(spec)) return null;

		let type = String(spec.type ?? "line").trim().toLowerCase();
		if (type === "donut" || type === "doughnut") {
			type = "pie";
		}
		if (!Ares.CHART_TYPES.includes(type)) return null;

		let series = Array.isArray(spec.series) ? spec.series : Array.isArray(spec.values) ? [{values:spec.values}] : [];
		let labels = Array.isArray(spec.labels) ? spec.labels : [];

		//a pie has one series: small models also write each part as a series of one value
		if (type === "pie" && series.length > 1) {
			const One = entry=> Array.isArray(entry?.values) ? (entry.values.length === 1 ? entry.values[0] : undefined) : entry?.value;
			if (series.some(entry=> One(entry) === undefined)) return null;
			labels = series.map((entry, i)=> entry?.name ?? labels[i] ?? i + 1);
			series = [{values:series.map(One)}];
		}

		if (series.length === 0 || series.length > Ares.CHART.colors.length) return null;

		const count = Math.max(labels.length, ...series.map(entry=> Array.isArray(entry?.values) ? entry.values.length : 0));
		if (count === 0) return null;
		if (type === "line" ? count > Ares.CHART.maxPoints : count * series.length > Ares.CHART.maxBars) return null;

		const Value = value=> {
			const number = typeof value === "string" && value.trim() ? Number(value) : value;
			return typeof number === "number" && Number.isFinite(number) ? number : null;
		};

		const chart = {
			type,
			title : String(spec.title ?? "").trim(),
			unit  : String(spec.unit ?? "").trim(),
			labels: Array.from({length:count}, (_, i)=> String(labels[i] ?? i + 1).trim()),
			series: series.map((entry, i)=> ({
				name  : String(entry?.name ?? `Series ${i + 1}`).trim(),
				color : Ares.CHART.colors[i],
				values: Array.from({length:count}, (_, j)=> Value(Array.isArray(entry?.values) ? entry.values[j] : null))
			}))
		};

		//a pie's parts are shares of a whole, so none is below zero
		if (type === "pie") {
			return chart.series[0].values.some(value=> value > 0) && !chart.series[0].values.some(value=> value < 0) ? chart : null;
		}

		return chart.series.some(entry=> entry.values.some(value=> value !== null)) ? chart : null;
	}

	//The SVG of the chart a chart code block's JSON describes, or null while it is none. Its marks carry the classes CHART_MOTION
	//animates, which do nothing without it.
	static ChartSvg(json) {
		const chart = Ares.ParseChart(json);
		if (!chart) return null;

		const {width, pad, font, ink} = Ares.CHART;
		const parts = [];
		let top = pad;

		if (chart.title) {
			parts.push(Ares.ChartText(pad, top + 14, Ares.ChartFit(chart.title, width - pad * 2, 14, 600), ` font-size="14" font-weight="600"`));
			top += 26;
		}

		if (chart.series.length > 1) {
			top = Ares.ChartLegend(parts, chart, top);
		}

		const height = chart.type === "bar" ? Ares.ChartBars(parts, chart, top)
			: chart.type === "pie" ? Ares.ChartPie(parts, chart, top)
			: Ares.ChartPlot(parts, chart, top);

		return `<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 ${width} ${height}" width="${width}" height="${height}" font-family="${font}" font-size="12" fill="${ink}">` +
			`<title>${WIN.EscapeHtml(chart.title || "Chart")}</title>${parts.join("")}</svg>`;
	}

	//the names of the series, in rows under the title, each after its line or its bars' color
	static ChartLegend(parts, chart, top) {
		const {width, pad, muted} = Ares.CHART;
		const Px = Ares.ChartPx;

		let x = pad, y = top;
		for (const series of chart.series) {
			const name = Ares.ChartFit(series.name, 200);
			const itemWidth = 18 + Ares.ChartWidth(name);
			if (x > pad && x + itemWidth > width - pad) {
				x = pad;
				y += 18;
			}

			parts.push(chart.type === "line"
				? `<line x1="${Px(x)}" y1="${y + 9}" x2="${Px(x + 12)}" y2="${y + 9}" stroke="${series.color}" stroke-width="2" stroke-linecap="round"/>`
				: `<rect x="${Px(x + 1)}" y="${y + 4}" width="10" height="10" rx="2" fill="${series.color}"/>`);

			parts.push(Ares.ChartText(x + 18, y + 13, name, ` fill="${muted}"`));

			x += itemWidth + 16;
		}

		return y + 26;
	}

	//A line or column chart: values up an axis from zero, labels along the bottom, as many as fit. Returns its height.
	static ChartPlot(parts, chart, top) {
		const {width, plot, pad, muted, grid, axis} = Ares.CHART;
		const line = chart.type === "line";
		const single = chart.series.length === 1;
		const count = chart.labels.length;

		const values = chart.series.flatMap(series=> series.values.filter(value=> value !== null));
		const scale = Ares.ChartTicks(values);
		const compact = Math.max(-scale.min, scale.max) >= 10_000;
		const tickTexts = scale.ticks.map(tick=> Ares.ChartNumber(tick, chart.unit, scale.decimals, compact));
		const left = pad + Math.max(...tickTexts.map(text=> Ares.ChartWidth(text))) + 8;

		//a single line ends in its last value
		const end = line && single ? chart.series[0].values.findLastIndex(value=> value !== null) : -1;
		const endText = end >= 0 ? Ares.ChartNumber(chart.series[0].values[end], chart.unit) : "";
		const right = width - pad - (endText ? Ares.ChartWidth(endText) + 10 : 0);

		const slot = (right - left) / (line ? Math.max(1, count - 1) : count);
		const X = i=> !line ? left + slot * (i + .5) : count === 1 ? (left + right) / 2 : left + slot * i;

		//single columns carry their values on their caps, when each fits over its column and none is below zero
		const capTexts = !line && single && values.every(value=> value >= 0) ? chart.series[0].values.map(value=> value === null ? "" : Ares.ChartNumber(value, chart.unit)) : [];
		const caps = capTexts.length > 0 && capTexts.every(text=> Ares.ChartWidth(text) <= slot - 4);

		const plotTop = top + (caps ? 20 : 6);
		const bottom = plotTop + plot;
		const Y = value=> bottom - (value - scale.min) / (scale.max - scale.min) * plot;

		scale.ticks.forEach((tick, i)=> {
			const y = Math.round(Y(tick)) + .5;
			parts.push(`<line x1="${Ares.ChartPx(left)}" y1="${y}" x2="${Ares.ChartPx(right)}" y2="${y}" stroke="${tick === 0 ? axis : grid}"/>`);
			parts.push(Ares.ChartText(left - 8, y + 4, tickTexts[i], ` fill="${muted}" text-anchor="end" style="font-variant-numeric:tabular-nums"`));
		});

		const labelWidth = Math.min(120, Math.max(...chart.labels.map(label=> Ares.ChartWidth(label))));
		const every = Math.max(1, Math.ceil((labelWidth + 12) / slot));
		for (let i = 0; i < count; i += every) {
			const text = Ares.ChartFit(chart.labels[i], Math.min(120, slot * every - 12));
			const half = Ares.ChartWidth(text) / 2;
			const x = Math.min(Math.max(X(i), pad + half), width - pad - half);
			parts.push(Ares.ChartText(x, bottom + 18, text, ` fill="${muted}" text-anchor="middle"`));
		}

		if (line) {
			for (const series of chart.series) {
				Ares.ChartLine(parts, series, X, Y);
			}

			if (endText) {
				parts.push(Ares.ChartText(X(end) + 10, Y(chart.series[0].values[end]) + 4, endText, ` class="late" style="animation-delay:.7s"`));
			}
		}
		else {
			const thickness = Math.max(1, Math.min(24, (slot * .8 - (chart.series.length - 1) * 2) / chart.series.length));
			const group = chart.series.length * (thickness + 2) - 2;
			chart.series.forEach((series, s)=> series.values.forEach((value, i)=> {
				if (value === null) return;

				const delay = Math.min(i * .04, .4);
				parts.push(Ares.ChartBar(true, X(i) - group / 2 + s * (thickness + 2), thickness, Y(0), Y(value), series.color, delay));
				if (caps) {
					parts.push(Ares.ChartText(X(i), Y(value) - 6, capTexts[i], ` text-anchor="middle" class="late" style="animation-delay:${+(delay + .35).toFixed(2)}s"`));
				}
			}));
		}

		return Math.ceil(bottom + 30);
	}

	//A bar chart: a row of bars for each label, from a baseline at zero, each with its value at its end. Returns its height.
	static ChartBars(parts, chart, top) {
		const {width, pad, muted, axis} = Ares.CHART;
		const thickness = chart.series.length === 1 ? 18 : 12;
		const row = chart.series.length * (thickness + 2) - 2; //the bars of one label
		const gap = 10;

		const values = chart.series.flatMap(series=> series.values.filter(value=> value !== null));
		const min = Math.min(0, ...values), max = Math.max(0, ...values);
		const compact = Math.max(-min, max) >= 10_000;
		const Text = value=> Ares.ChartNumber(value, chart.unit, null, compact);
		const Widest = list=> list.length ? Math.max(...list.map(value=> Ares.ChartWidth(Text(value)))) + 6 : 0;

		const names = chart.labels.map(label=> Ares.ChartFit(label, width * .3));
		const nameWidth = Math.max(...names.map(name=> Ares.ChartWidth(name)));
		const left = pad + nameWidth + 12 + Widest(values.filter(value=> value < 0));
		const right = width - pad - Widest(values.filter(value=> value > 0));
		const X = value=> left + (value - min) / (max - min || 1) * (right - left);

		let y = top + 4;
		chart.labels.forEach((_, i)=> {
			parts.push(Ares.ChartText(pad + nameWidth, y + row / 2 + 4, names[i], ` fill="${muted}" text-anchor="end"`));

			const delay = Math.min(i * .04, .4);
			chart.series.forEach((series, s)=> {
				const value = series.values[i];
				if (value === null) return;

				const barTop = y + s * (thickness + 2);
				parts.push(Ares.ChartBar(false, barTop, thickness, X(0), X(value), series.color, delay));
				parts.push(Ares.ChartText(X(value) + (value < 0 ? -6 : 6), barTop + thickness / 2 + 4, Text(value),
					` text-anchor="${value < 0 ? "end" : "start"}" class="late" style="animation-delay:${+(delay + .35).toFixed(2)}s"`));
			});

			y += row + gap;
		});

		const baseline = Math.round(X(0)) + .5;
		parts.push(`<line x1="${baseline}" y1="${top}" x2="${baseline}" y2="${y - gap + 4}" stroke="${axis}"/>`);
		return Math.ceil(y - gap + pad);
	}

	//A pie: the parts of one whole, largest first, clockwise from the top, beside a legend of each part's name, value and share.
	//Past the palette, the smallest parts fold into one gray Other. Returns its height.
	static ChartPie(parts, chart, top) {
		const {width, pad, colors, other, muted, axis} = Ares.CHART;
		const Px = Ares.ChartPx;
		const Width = text=> Ares.ChartWidth(text);
		const radius = 100;

		const slices = chart.labels.map((label, i)=> ({label, value:chart.series[0].values[i]}))
			.filter(slice=> slice.value !== null)
			.sort((a, b)=> b.value - a.value);
		if (slices.length > colors.length) {
			const rest = slices.splice(colors.length - 1);
			slices.push({label:"Other", value:rest.reduce((sum, slice)=> sum + slice.value, 0), other:true});
		}

		//the last slice touches the first: of five, the fifth color is too close to the first, so the fourth and fifth swap
		const order = slices.filter(slice=> slice.value > 0).length === 5 ? [0, 1, 2, 4, 3] : [];
		slices.forEach((slice, i)=> slice.color = slice.other ? other : colors[order[i] ?? i]);

		const total = slices.reduce((sum, slice)=> sum + slice.value, 0);
		const Share = share=> new Intl.NumberFormat(undefined, {style:"percent", maximumFractionDigits:share > 0 && share < .01 ? 1 : 0}).format(share);

		//values in percent that add up to the whole are their own shares
		const percent = chart.unit.startsWith("%") && Math.abs(total - 100) < .5;
		const compact = total >= 10_000;
		const values = slices.map(slice=> Ares.ChartNumber(slice.value, chart.unit, null, compact));
		const shares = percent ? null : slices.map(slice=> Share(slice.value / total));
		const totalText = percent || slices.length < 2 ? null : Ares.ChartNumber(total, chart.unit, null, compact);

		//the legend, in columns: the name after its color, the value, then the share
		const legendLeft = pad + radius * 2 + 32;
		const valueWidth = Math.max(...values.map(Width), totalText ? Width(totalText) : 0);
		const shareWidth = shares ? Math.max(...shares.map(Width)) : 0;
		const room = width - pad - legendLeft - 18 - 16 - valueWidth - (shares ? 12 + shareWidth : 0);
		const names = slices.map(slice=> Ares.ChartFit(slice.label, room));
		const nameWidth = Math.max(...names.map(Width), totalText ? Width("Total") : 0);
		const valueRight = legendLeft + 18 + nameWidth + 16 + valueWidth;
		const shareRight = valueRight + 12 + shareWidth;

		const legendHeight = slices.length * 20 + (totalText ? 28 : 0);
		const height = Math.max(radius * 2, legendHeight);
		const cx = pad + radius;
		const cy = top + 4 + height / 2;

		const numbers = ` text-anchor="end" style="font-variant-numeric:tabular-nums"`;
		let y = top + 4 + (height - legendHeight) / 2;
		slices.forEach((slice, i)=> {
			parts.push(`<rect x="${Px(legendLeft + 1)}" y="${Px(y + 5)}" width="10" height="10" rx="2" fill="${slice.color}"/>`);
			parts.push(Ares.ChartText(legendLeft + 18, y + 14, names[i], ` fill="${muted}"`));
			parts.push(Ares.ChartText(valueRight, y + 14, values[i], numbers));
			if (shares) {
				parts.push(Ares.ChartText(shareRight, y + 14, shares[i], ` fill="${muted}"${numbers}`));
			}
			y += 20;
		});

		if (totalText) {
			const rule = Math.round(y + 4) + .5;
			parts.push(`<line x1="${Px(legendLeft)}" y1="${rule}" x2="${Px(shares ? shareRight : valueRight)}" y2="${rule}" stroke="${axis}"/>`);
			parts.push(Ares.ChartText(legendLeft + 18, y + 22, "Total", ` fill="${muted}"`));
			parts.push(Ares.ChartText(valueRight, y + 22, totalText, ` font-weight="600"${numbers}`));
		}

		//the slices, apart by a line of the background, each with its share on it where that fits
		const Point = (angle, distance)=> `${Px(cx + Math.cos(angle) * distance)},${Px(cy + Math.sin(angle) * distance)}`;
		const inner = radius * .64;
		const shapes = [], labels = [];
		let angle = -Math.PI / 2;
		for (const slice of slices) {
			const sweep = slice.value / total * Math.PI * 2;
			if (sweep <= 0) continue;

			const full = sweep > Math.PI * 2 - 1e-6;
			shapes.push(full
				? `<circle cx="${Px(cx)}" cy="${Px(cy)}" r="${radius}" fill="${slice.color}"/>`
				: `<path d="M${Px(cx)},${Px(cy)}L${Point(angle, radius)}A${radius},${radius} 0 ${sweep > Math.PI ? 1 : 0} 1 ${Point(angle + sweep, radius)}Z" fill="${slice.color}"/>`);

			const text = Share(slice.value / total);
			if (full || sweep * inner >= Ares.ChartWidth(text, 12, 600) + 10) {
				const middle = angle + sweep / 2;
				const x = full ? cx : cx + Math.cos(middle) * inner;
				const textY = full ? cy : cy + Math.sin(middle) * inner;
				labels.push(Ares.ChartText(x, textY + 4, text, ` fill="#fff" font-weight="600" text-anchor="middle" class="late" style="animation-delay:.7s"`));
			}
			angle += sweep;
		}

		//animated, a mask sweeps the slices in clockwise from the top: its ring, as wide as the pie, draws like a line
		const half = (radius + 2) / 2;
		parts.push(`<mask id="sweep"><path class="draw" pathLength="1" d="M${Px(cx)},${Px(cy - half)}A${half},${half} 0 1 1 ${Px(cx)},${Px(cy + half)}A${half},${half} 0 1 1 ${Px(cx)},${Px(cy - half)}" fill="none" stroke="#fff" stroke-width="${radius + 2}"/></mask>`);
		parts.push(`<g mask="url(#sweep)" stroke="${Ares.DIAGRAM_BACKGROUND}" stroke-width="2" stroke-linejoin="round">${shapes.join("")}</g>`);
		parts.push(...labels);

		return Math.ceil(top + 4 + height + pad);
	}

	//a series' line, broken where a value is missing, with a dot where a value stands alone and a ringed dot at its end
	static ChartLine(parts, series, X, Y) {
		const Px = Ares.ChartPx;
		const values = series.values;
		const last = values.findLastIndex(value=> value !== null);
		if (last < 0) return;

		let path = "";
		const dots = [];
		values.forEach((value, i)=> {
			if (value === null) return;

			const opens = i === 0 || values[i - 1] === null;
			path += `${opens ? "M" : "L"}${Px(X(i))},${Px(Y(value))}`;
			if (opens && (values[i + 1] ?? null) === null && i !== last) {
				dots.push(`<circle class="late" style="animation-delay:.4s" cx="${Px(X(i))}" cy="${Px(Y(value))}" r="3" fill="${series.color}"/>`);
			}
		});

		parts.push(`<path class="draw" pathLength="1" d="${path}" fill="none" stroke="${series.color}" stroke-width="2" stroke-linejoin="round" stroke-linecap="round"/>`);
		parts.push(...dots);
		parts.push(`<circle class="late" style="animation-delay:.7s" cx="${Px(X(last))}" cy="${Px(Y(values[last]))}" r="5" fill="${series.color}" stroke="${Ares.DIAGRAM_BACKGROUND}" stroke-width="2"/>`);
	}

	//A bar from base to end, both along y when vertical or else along x, with across and thickness the other way. It is rounded at its
	//data end only, and grows from its base when animated.
	static ChartBar(vertical, across, thickness, base, end, color, delay) {
		const Px = Ares.ChartPx;
		const radius = Math.min(4, thickness / 2, Math.abs(end - base));
		const near = end - (Math.sign(end - base) || 1) * radius;
		const a = across, b = across + thickness;

		const path = vertical
			? `M${Px(a)},${Px(base)}V${Px(near)}Q${Px(a)},${Px(end)} ${Px(a + radius)},${Px(end)}H${Px(b - radius)}Q${Px(b)},${Px(end)} ${Px(b)},${Px(near)}V${Px(base)}Z`
			: `M${Px(base)},${Px(a)}H${Px(near)}Q${Px(end)},${Px(a)} ${Px(end)},${Px(a + radius)}V${Px(b - radius)}Q${Px(end)},${Px(b)} ${Px(near)},${Px(b)}H${Px(base)}Z`;
		const direction = vertical ? (end <= base ? "up" : "down") : (end >= base ? "right" : "left");
		return `<path class="grow ${direction}" style="animation-delay:${+delay.toFixed(2)}s" d="${path}" fill="${color}"/>`;
	}

	//an axis from zero to past the values, in about four round steps
	static ChartTicks(values) {
		let min = 0, max = 0;
		for (const value of values) {
			min = Math.min(min, value);
			max = Math.max(max, value);
		}
		if (min === max) {
			max = 1;
		}

		const raw = (max - min) / 4;
		const power = 10 ** Math.floor(Math.log10(raw));
		const multiple = [1, 2, 2.5, 5, 10].find(multiple=> multiple * power >= raw * (1 - 1e-9));
		const step = multiple * power;
		const decimals = Math.max(0, Math.ceil(-Math.log10(step) - 1e-9) + (multiple === 2.5 ? 1 : 0));
		const low = Math.floor(min / step + 1e-9) * step;
		const high = Math.ceil(max / step - 1e-9) * step;

		const ticks = [];
		for (let i = 0; low + i * step <= high + step / 2; i++) {
			ticks.push(Number((low + i * step).toFixed(decimals)) || 0);
		}

		return {min:low, max:high, ticks, decimals};
	}

	//a value as a chart prints it, in the user's locale and with its unit: compact from 10,000, else with decimals when given
	static ChartNumber(value, unit, decimals = null, compact = Math.abs(value) >= 10_000) {
		const options = compact ? {notation:"compact", maximumFractionDigits:1}
			: decimals === null ? {maximumFractionDigits:2}
			: {minimumFractionDigits:decimals, maximumFractionDigits:decimals};
		const text = new Intl.NumberFormat(undefined, options).format(value || 0);

		if (!unit) return text;
		return /^[%°]/.test(unit) ? text + unit : `${text} ${unit}`;
	}

	static ChartText(x, y, text, attributes = "") {
		return `<text x="${Ares.ChartPx(x)}" y="${Ares.ChartPx(y)}"${attributes}>${WIN.EscapeHtml(text)}</text>`;
	}

	static ChartPx(value) {
		return Math.round(value * 10) / 10;
	}

	static ChartWidth(text, size = 12, weight = 400) {
		const context = Ares.chartContext ??= document.createElement("canvas").getContext("2d");
		context.font = `${weight} ${size}px ${Ares.CHART.font}`;
		return context.measureText(text).width;
	}

	//text cut with an ellipsis to fit max pixels
	static ChartFit(text, max, size = 12, weight = 400) {
		if (Ares.ChartWidth(text, size, weight) <= max) return text;

		let end = text.length;
		while (end > 1 && Ares.ChartWidth(`${text.slice(0, end)}…`, size, weight) > max) {
			end--;
		}
		return `${text.slice(0, end).trimEnd()}…`;
	}

	static AddCodeCopyButtons(fragment) {
		const doc = fragment.ownerDocument;
		for (const pre of fragment.querySelectorAll("pre")) {
			const code = pre.querySelector("code");

			if (!code) continue;

			const wrapper = doc.createElement("div");
			wrapper.className = "ares-code-block";

			const button = doc.createElement("button");
			button.type = "button";
			button.className = "ares-code-copy";
			button.setAttribute("aria-label", "Copy code");

			let resetTimer = null;
			const ResetFeedback = ()=> {
				clearTimeout(resetTimer);
				resetTimer = null;
				button.textContent = "Copy";
				button.style.backgroundImage = "url(mono/copy.svg)";
				button.setAttribute("aria-label", "Copy code");
			};

			ResetFeedback();
			button.onclick = async ()=> {
				ResetFeedback();
				wrapper.querySelector(".ares-code-copy-error")?.remove();
				button.disabled = true;

				try {
					await Ares.CopyText(code.textContent, code.ownerDocument);
					button.textContent = "Copied";
					button.style.backgroundImage = "url(mono/checked.svg)";
					button.setAttribute("aria-label", "Code copied");
					resetTimer = setTimeout(ResetFeedback, 2000);
				}
				catch {
					const error = doc.createElement("div");
					error.className = "ares-error ares-code-copy-error";
					error.setAttribute("role", "alert");
					error.textContent = "Unable to copy";
					wrapper.appendChild(error);
				}
				finally {
					button.disabled = false;
				}
			};

			pre.replaceWith(wrapper);
			wrapper.append(pre, button);
		}
	}

	static AddTableButtons(fragment) {
		for (const table of fragment.querySelectorAll("table")) {
			const wrapper = Ares.CreateDownloadBlock(fragment.ownerDocument, "Download table", Ares.TABLE_FORMATS, format=> Ares.DownloadTable(wrapper, format));
			table.replaceWith(wrapper);
			wrapper.prepend(table);
		}
	}

	//a block with a download button, whose menu lists the formats and calls save with the one picked
	static CreateDownloadBlock(doc, label, formats, save) {
		const wrapper = doc.createElement("div");
		wrapper.className = "ares-download-block";
		wrapper.addEventListener("focusout", event=> {
			if (!wrapper.contains(event.relatedTarget)) {
				Ares.SetDownloadMenuOpen(wrapper, false);
			}
		});

		const button = doc.createElement("button");
		button.type = "button";
		button.className = "ares-download";
		button.title = "Download";
		button.setAttribute("aria-label", label);
		button.setAttribute("aria-haspopup", "menu");
		button.setAttribute("aria-expanded", "false");
		button.onclick = ()=> Ares.SetDownloadMenuOpen(wrapper, !wrapper.querySelector(":scope > .ares-download-menu"), formats, save);

		wrapper.appendChild(button);
		return wrapper;
	}

	static SetDownloadMenuOpen(wrapper, open, formats, save) {
		const button = wrapper.querySelector(":scope > .ares-download");
		wrapper.querySelector(":scope > .ares-download-menu")?.remove();
		button.setAttribute("aria-expanded", String(open));
		if (!open) return;

		const doc = wrapper.ownerDocument;
		const menu = doc.createElement("div");
		menu.className = "ares-download-menu";
		menu.setAttribute("role", "menu");
		menu.setAttribute("aria-label", "Download as");

		for (const format of formats) {
			const item = doc.createElement("button");
			item.type = "button";
			item.tabIndex = -1;
			item.setAttribute("role", "menuitem");
			item.textContent = format.label;
			item.onclick = ()=> {
				button.focus({preventScroll:true});
				Ares.SetDownloadMenuOpen(wrapper, false);
				save(format);
			};
			menu.appendChild(item);
		}

		menu.onkeydown = event=> {
			const items = [...menu.querySelectorAll("[role=menuitem]")];
			const index = items.indexOf(doc.activeElement);

			switch (event.key) {
			case "Escape":
				button.focus({preventScroll:true});
				Ares.SetDownloadMenuOpen(wrapper, false);
				break;

			case "ArrowDown":
				items[(index + 1) % items.length].focus();
				break;

			case "ArrowUp":
				items[index < 1 ? items.length - 1 : index - 1].focus();
				break;

			case "Home":
				items[0].focus();
				break;

			case "End":
				items.at(-1).focus();
				break;

			default:
				return;
			}

			event.preventDefault();
			event.stopPropagation();
		};

		wrapper.appendChild(menu);
		menu.scrollIntoView({block:"nearest"});
		menu.firstElementChild.focus({preventScroll:true});
	}

	static DownloadTable(wrapper, format) {
		const table = wrapper.querySelector(":scope > table");
		const rows = Array.from(table.rows, row=> Array.from(row.cells, cell=> cell.textContent.trim()));

		//named after the heading above it
		let title = "";
		for (let node = wrapper.previousElementSibling; node && !node.classList.contains("ares-download-block"); node = node.previousElementSibling) {
			if (/^H[1-6]$/.test(node.tagName)) {
				title = node.textContent;
				break;
			}
		}

		Ares.SaveTable(wrapper.ownerDocument, title, rows, table.tHead?.rows.length ?? 0, format);
	}

	static SaveTable(doc, title, rows, header, format) {
		Ares.SaveBlob(doc, format.Create(rows, header), Ares.FileName(title, "table", format.extension));
	}

	static FileName(title, fallback, extension) {
		const name = title.replace(/[<>:"\/\\|?*\u0000-\u001F]+/g, " ").replace(/\s+/g, " ").trim().slice(0, 64).replace(/[. ]+$/, "") || fallback;
		const stamp = new Date().toISOString().replace(/[:.]/g, "-").slice(0, 19);
		return `${name}_${stamp}.${extension}`;
	}

	//only a number that reads back the same, so 007, 1.10 and long serial numbers stay text
	static IsPlainNumber(value) {
		const number = Number(value);
		return Number.isFinite(number) && String(number) === value;
	}

	static TableToText(rows, header) {
		const widths = [];
		for (const row of rows) {
			row.forEach((cell, i)=> widths[i] = Math.max(widths[i] ?? 0, cell.length));
		}

		const lines = rows.map(row=> widths.map((width, i)=> (row[i] ?? "").padEnd(width)).join("  ").trimEnd());
		if (header > 0) {
			lines.splice(header, 0, widths.map(width=> "-".repeat(width)).join("  "));
		}

		return new Blob([lines.join("\r\n") + "\r\n"], {type:"text/plain"});
	}

	//a cell that starts like a formula gets an apostrophe, so a spreadsheet shows it as text
	static TableToCsv(rows) {
		const Field = value=> {
			if (/^[=+\-@]/.test(value) && !Ares.IsPlainNumber(value)) {
				value = `'${value}`;
			}
			return /[",\r\n]/.test(value) ? `"${value.replaceAll("\"", "\"\"")}"` : value;
		};

		return new Blob(["\uFEFF", rows.map(row=> row.map(Field).join(",")).join("\r\n") + "\r\n"], {type:"text/csv"});
	}

	static TableToXlsx(rows, header) {
		const Escape = text=> text
			.replace(/[\u0000-\u0008\u000B\u000C\u000E-\u001F\uFFFE\uFFFF]|[\uD800-\uDBFF](?![\uDC00-\uDFFF])|(?<![\uD800-\uDBFF])[\uDC00-\uDFFF]/g, "")
			.replaceAll("&", "&amp;").replaceAll("<", "&lt;").replaceAll(">", "&gt;");

		const Column = index=> {
			let name = "";
			for (let n = index + 1; n > 0; n = Math.floor((n - 1) / 26)) {
				name = String.fromCharCode(65 + (n - 1) % 26) + name;
			}
			return name;
		};

		const widths = [];
		const sheetRows = rows.map((row, r)=> {
			const cells = row.map((value, c)=> {
				widths[c] = Math.max(widths[c] ?? 8, Math.min(value.length, 60));
				if (!value) return "";

				const reference = `${Column(c)}${r + 1}`;
				if (r >= header && Ares.IsPlainNumber(value)) {
					return `<c r="${reference}"><v>${value}</v></c>`;
				}

				const bold = r < header ? " s=\"1\"" : "";
				return `<c r="${reference}"${bold} t="inlineStr"><is><t xml:space="preserve">${Escape(value.slice(0, 32767))}</t></is></c>`;
			});
			return `<row r="${r + 1}">${cells.join("")}</row>`;
		});

		const columns = widths.map((width, c)=> `<col min="${c + 1}" max="${c + 1}" width="${width + 2}" customWidth="1"/>`).join("");
		const frozen = header > 0 ? `<sheetViews><sheetView workbookViewId="0"><pane ySplit="${header}" topLeftCell="A${header + 1}" activePane="bottomLeft" state="frozen"/></sheetView></sheetViews>` : "";

		const declaration = "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>\n";
		const main = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
		const relationships = "http://schemas.openxmlformats.org/package/2006/relationships";
		const office = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
		const type = "application/vnd.openxmlformats-officedocument.spreadsheetml";

		return Ares.Zip([
			["[Content_Types].xml", declaration
				+ "<Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\">"
				+ "<Default Extension=\"rels\" ContentType=\"application/vnd.openxmlformats-package.relationships+xml\"/>"
				+ "<Default Extension=\"xml\" ContentType=\"application/xml\"/>"
				+ `<Override PartName="/xl/workbook.xml" ContentType="${type}.sheet.main+xml"/>`
				+ `<Override PartName="/xl/worksheets/sheet1.xml" ContentType="${type}.worksheet+xml"/>`
				+ `<Override PartName="/xl/styles.xml" ContentType="${type}.styles+xml"/>`
				+ "</Types>"],

			["_rels/.rels", declaration
				+ `<Relationships xmlns="${relationships}"><Relationship Id="rId1" Type="${office}/officeDocument" Target="xl/workbook.xml"/></Relationships>`],

			["xl/workbook.xml", declaration
				+ `<workbook xmlns="${main}" xmlns:r="${office}"><sheets><sheet name="Table" sheetId="1" r:id="rId1"/></sheets></workbook>`],

			["xl/_rels/workbook.xml.rels", declaration
				+ `<Relationships xmlns="${relationships}">`
				+ `<Relationship Id="rId1" Type="${office}/worksheet" Target="worksheets/sheet1.xml"/>`
				+ `<Relationship Id="rId2" Type="${office}/styles" Target="styles.xml"/>`
				+ "</Relationships>"],

			["xl/styles.xml", declaration
				+ `<styleSheet xmlns="${main}">`
				+ "<fonts count=\"2\"><font><sz val=\"11\"/><name val=\"Calibri\"/></font><font><b/><sz val=\"11\"/><name val=\"Calibri\"/></font></fonts>"
				+ "<fills count=\"2\"><fill><patternFill patternType=\"none\"/></fill><fill><patternFill patternType=\"gray125\"/></fill></fills>"
				+ "<borders count=\"1\"><border><left/><right/><top/><bottom/><diagonal/></border></borders>"
				+ "<cellStyleXfs count=\"1\"><xf numFmtId=\"0\" fontId=\"0\" fillId=\"0\" borderId=\"0\"/></cellStyleXfs>"
				+ "<cellXfs count=\"2\">"
				+ "<xf numFmtId=\"0\" fontId=\"0\" fillId=\"0\" borderId=\"0\" xfId=\"0\"/>"
				+ "<xf numFmtId=\"0\" fontId=\"1\" fillId=\"0\" borderId=\"0\" xfId=\"0\" applyFont=\"1\"/>"
				+ "</cellXfs>"
				+ "<cellStyles count=\"1\"><cellStyle name=\"Normal\" xfId=\"0\" builtinId=\"0\"/></cellStyles>"
				+ "</styleSheet>"],

			["xl/worksheets/sheet1.xml", declaration
				+ `<worksheet xmlns="${main}">${frozen}<cols>${columns}</cols><sheetData>${sheetRows.join("")}</sheetData></worksheet>`]
		], `${type}.sheet`);
	}

	//a ZIP archive of text files, stored without compression
	static Zip(files, type) {
		const table = Uint32Array.from({length:256}, (_, n)=> {
			for (let k = 0; k < 8; k++) {
				n = n & 1 ? 0xEDB88320 ^ (n >>> 1) : n >>> 1;
			}
			return n;
		});

		const Crc32 = bytes=> {
			let crc = 0xFFFFFFFF;
			for (const byte of bytes) {
				crc = table[(crc ^ byte) & 0xFF] ^ (crc >>> 8);
			}
			return (crc ^ 0xFFFFFFFF) >>> 0;
		};

		const encoder = new TextEncoder();
		const now = new Date();
		const time = now.getHours() << 11 | now.getMinutes() << 5 | now.getSeconds() >> 1;
		const date = now.getFullYear() - 1980 << 9 | now.getMonth() + 1 << 5 | now.getDate();

		const entries = [];
		const directory = [];
		let offset = 0;

		for (const [name, text] of files) {
			const path = encoder.encode(name);
			const data = encoder.encode(text);
			const crc = Crc32(data);

			const local = new DataView(new ArrayBuffer(30));
			local.setUint32(0, 0x04034B50, true);
			local.setUint16(4, 20, true);
			local.setUint16(10, time, true);
			local.setUint16(12, date, true);
			local.setUint32(14, crc, true);
			local.setUint32(18, data.length, true);
			local.setUint32(22, data.length, true);
			local.setUint16(26, path.length, true);

			const central = new DataView(new ArrayBuffer(46));
			central.setUint32(0, 0x02014B50, true);
			central.setUint16(4, 20, true);
			central.setUint16(6, 20, true);
			central.setUint16(12, time, true);
			central.setUint16(14, date, true);
			central.setUint32(16, crc, true);
			central.setUint32(20, data.length, true);
			central.setUint32(24, data.length, true);
			central.setUint16(28, path.length, true);
			central.setUint32(42, offset, true);

			entries.push(local, path, data);
			directory.push(central, path);
			offset += 30 + path.length + data.length;
		}

		const end = new DataView(new ArrayBuffer(22));
		end.setUint32(0, 0x06054B50, true);
		end.setUint16(8, files.length, true);
		end.setUint16(10, files.length, true);
		end.setUint32(12, directory.reduce((size, part)=> size + part.byteLength, 0), true);
		end.setUint32(16, offset, true);

		return new Blob([...entries, ...directory, end], {type});
	}

	static SaveBlob(doc, blob, name) {
		const view = doc.defaultView ?? window;
		const url = view.URL.createObjectURL(blob);
		const link = doc.createElement("a");
		link.href = url;
		link.download = name;
		doc.body.appendChild(link);
		link.click();
		link.remove();
		setTimeout(()=> view.URL.revokeObjectURL(url), 1000);
	}

	static async CopyText(text, doc) {
		try {
			const clipboard = doc.defaultView?.navigator.clipboard;
			if (clipboard?.writeText) {
				await clipboard.writeText(text);
				return;
			}
		}
		catch {}

		const focused = doc.activeElement;
		const selection = doc.getSelection();
		const ranges = Array.from({length:selection.rangeCount}, (_, index)=> selection.getRangeAt(index).cloneRange());

		const textarea = doc.createElement("textarea");
		textarea.value = text;
		textarea.readOnly = true;
		textarea.tabIndex = -1;
		textarea.style.cssText = "position:fixed;top:0;left:0;opacity:0;pointer-events:none";

		doc.body.appendChild(textarea);

		try {
			textarea.select();
			if (!doc.execCommand("copy")) throw new Error("Copy failed");
		}
		finally {
			textarea.remove();
			if (focused?.isConnected) focused.focus({preventScroll:true});
			selection.removeAllRanges();
			for (const range of ranges) {
				if (range.commonAncestorContainer.isConnected) selection.addRange(range);
			}
		}
	}

	static async ReadChatStream(response, onEvent) {
		if (!response.body) throw new Error("The agent returned no response stream.");

		const reader = response.body.getReader();
		const decoder = new TextDecoder();

		try {
			let pending = "";

			while (true) {
				const {value, done} = await reader.read();
				pending += done ? decoder.decode() : decoder.decode(value, {stream:true});

				let newline;
				while ((newline = pending.indexOf("\n")) !== -1) {
					const line = pending.slice(0, newline).trim();
					pending = pending.slice(newline + 1);
					if (line.length > 0) onEvent(JSON.parse(line));
				}

				if (done) break;
			}
			if (pending.trim().length > 0) onEvent(JSON.parse(pending));
		}
		finally {
			await reader.cancel().catch(()=> {});
			reader.releaseLock();
		}
	}

	//grown is how much the content grew since the chat was last placed, which does not count as scrolling away
	IsScrolledToBottom(grown = 0) {
		return this.chatBox.scrollTop + this.chatBox.clientHeight - this.chatBox.scrollHeight + grown >= -96;
	}

	SetPendingUsage(usage, context = null) {
		this.pendingUsage = usage;
		if (Number.isFinite(context)) this.pendingContext = context;
		this.UpdateTokenCounter();
	}

	//The context size Ollama runs a model with is known once the model is loaded, as it is after a response, unless its agent sets one.
	//It may differ from the one read before: Ollama loads a model again for a request that asks for another size, or for its default.
	async RefreshContextWindow() {
		const connection = this.connection;
		if (connection?.provider !== "ollama") return;

		try {
			const response = await fetch(`ares/models?id=${encodeURIComponent(connection.agent)}&model=${encodeURIComponent(connection.model)}`, {cache:"no-store"});
			if (response.status !== 200) return;
			const json = await response.json();
			if (this.connection !== connection || this.pendingResponse || json.revision !== connection.revision || !Number.isFinite(json.context) || json.context === connection.context) return;

			this.connection = Object.freeze({...connection, context:json.context});
			this.UpdateTokenCounter();
		}
		catch { }
	}

	//Token usage added up: every count, estimated when any part was.
	static SumUsage(list) {
		const parts = list.filter(usage=> usage && typeof usage === "object");
		if (parts.length === 0) return null;

		const sum = {input:0, output:0, cachedInput:0, cacheWrite:0, reasoning:0, calls:0, estimated:false};
		for (const usage of parts) {
			for (const key of ["input", "output", "cachedInput", "cacheWrite", "reasoning", "calls"]) {
				if (Number.isFinite(usage[key])) sum[key] += usage[key];
			}
			sum.estimated ||= usage.estimated === true;
		}
		sum.total = sum.input + sum.output;
		return sum;
	}

	UpdateTokenCounter() {
		if (!this.tokenCounter) return;

		const usage = Ares.SumUsage([this.savedUsage, this.pendingUsage]);
		const hidden = !usage || usage.total === 0;
		if (this.tokenCounter.hidden !== hidden) {
			this.tokenCounter.hidden = hidden;
			this.LayoutComposer(); //the chat makes room for it
		}

		if (hidden) return;

		const text = `${usage.estimated ? "~" : ""}${Ares.FormatTokens(usage.total)} tokens`;
		if (this.tokenCount.textContent !== text) this.tokenCount.textContent = text;
		Ares.SetTip(this.tokenCount, `${usage.calls.toLocaleString()} ${usage.calls === 1 ? "call" : "calls"}, ${Ares.FormatTokens(usage.input)} input, ${Ares.FormatTokens(usage.output)} output`);

		//how much of the selected model's context window the last call filled, while its size is known
		const context = this.pendingContext ?? this.savedContext;
		const size = this.connection?.context ?? null;
		const known = Number.isFinite(context) && size > 0;
		if (this.contextPie.hidden === known) {
			this.contextPie.hidden = !known;
			this.LayoutComposer();
		}

		if (!known) return;

		const path = Ares.ContextPiePath(context / size);
		if (this.contextSlice.getAttribute("d") !== path) {
			this.contextSlice.setAttribute("d", path);
		}

		this.contextPie.classList.toggle("ares-context-full", context / size >= .8);
		Ares.SetTip(this.contextPie, `Context: ${Ares.FormatTokens(context)} / ${Ares.FormatTokens(size)}`);
		this.contextPie.setAttribute("aria-label", `Context: ${Ares.FormatTokens(context)} of ${Ares.FormatTokens(size)} tokens`);
	}

	static SetTip(element, tip) {
		if (element.getAttribute("tip") !== tip) element.setAttribute("tip", tip);
	}

	//A pie in the counter's color: its outline, and its slice, of how much of the context window the last call filled. Returns the slice.
	static CreateContextPie(container) {
		const doc = container.ownerDocument;
		const svg = doc.createElementNS("http://www.w3.org/2000/svg", "svg");
		svg.setAttribute("width", "16");
		svg.setAttribute("height", "16");
		svg.setAttribute("viewBox", "0 0 20 20");
		svg.setAttribute("aria-hidden", "true");

		const slice = doc.createElementNS("http://www.w3.org/2000/svg", "path");
		slice.setAttribute("class", "ares-context-slice");

		const outline = doc.createElementNS("http://www.w3.org/2000/svg", "circle");
		outline.setAttribute("cx", "10");
		outline.setAttribute("cy", "10");
		outline.setAttribute("r", "9");

		svg.append(slice, outline);
		container.appendChild(svg);
		return slice;
	}

	//The slice of a share, clockwise from the top, the whole pie past it.
	static ContextPiePath(share) {
		const angle = Math.min(Math.max(share, 0), 1) * 2 * Math.PI;
		if (angle === 0) return "";
		if (angle === 2 * Math.PI) return "M10 1A9 9 0 1 1 10 19A9 9 0 1 1 10 1Z";

		const x = 10 + 9 * Math.sin(angle), y = 10 - 9 * Math.cos(angle);
		return `M10 10L10 1A9 9 0 ${angle > Math.PI ? 1 : 0} 1 ${x.toFixed(2)} ${y.toFixed(2)}Z`;
	}

	static FormatTimestamp(time) {
		const date = new Date(time);
		return date.toDateString() === new Date().toDateString()
			? date.toLocaleTimeString(UI.regionalFormat)
			: date.toLocaleString(UI.regionalFormat);
	}

	static CreateTimestamp(time) {
		const label = document.createElement("div");
		label.className = "ares-timestamp";
		label.textContent = time;
		return label;
	}

	//direction is out for the user's own message, team for someone else's, and in for a response
	CreateBubble(direction, sender, alias, color, time) {
		let group;

		const wrapper = document.createElement("div");
		wrapper.tabIndex = 0;
		wrapper.className = direction === "out" ? "out" : "in";

		const bubble = document.createElement("div");
		bubble.className = "ares-bubble";

		if (this.lastBubble && this.lastBubble.sender === sender) {
			if (direction === "out") {
				const timeLabel = Ares.CreateTimestamp(time);

				this.lastBubble.bubble.style.borderBottomRightRadius = "2px";
				bubble.style.borderTopRightRadius = "2px";

				wrapper.append(timeLabel, bubble);
			}
			else {
				this.lastBubble.bubble.style.borderBottomLeftRadius = "2px";
				bubble.style.borderTopLeftRadius = "2px";
				wrapper.append(bubble);
				if (direction === "team") wrapper.append(Ares.CreateTimestamp(time));
			}

			group = this.lastBubble.group;
		}
		else {
			group = document.createElement("div");
			group.className = direction === "in" ? "ares-group ares-response" : direction === "team" ? "ares-group ares-teammate" : "ares-group";

			const avatar = document.createElement("div");
			avatar.className = "ares-avatar";

			if (direction !== "in") {
				avatar.style.backgroundColor = color;
			}

			group.appendChild(avatar);

			if (direction === "out") {
				const timeLabel = Ares.CreateTimestamp(time);

				group.style.textAlign = "right";
				group.style.paddingRight = "36px";
				avatar.style.right = "4px";

				wrapper.append(timeLabel, bubble);
			}
			else if (direction === "team") {
				group.setAttribute("sender", alias);
				group.style.textAlign = "left";
				group.style.paddingLeft = "36px";
				avatar.style.left = "4px";

				wrapper.append(bubble, Ares.CreateTimestamp(time));
			}
			else {
				wrapper.append(bubble);
			}

			if (direction === "in") this.AddResponseButtons(group);
			this.chatBox.appendChild(group);
		}

		this.lastBubble = {
			group: group,
			bubble: bubble,
			sender: sender
		};

		const isScrolledToBottom = this.IsScrolledToBottom();

		group.insertBefore(wrapper, group.querySelector(":scope > .ares-speak"));

		if (isScrolledToBottom && !this.restoringHistory) {
			setTimeout(()=> wrapper.scrollIntoView({behavior:"smooth"}), 50);
		}

		return bubble;
	}

	CreateTextBubble(text, direction, sender, alias, color, time, branchRequestId = null) {
		if (text.length === 0) return;

		const bubble = this.CreateBubble(direction, sender, alias, color, time);
		if (direction === "in") Ares.RenderMarkdown(bubble, text, this);
		else Ares.RenderUserMessage(bubble, text, this);

		if (direction === "in") {
			const response = bubble.closest(".ares-response");
			if (branchRequestId) response._branchRequestId = branchRequestId;
			this.UpdateResponseButtons(response);
		}

		return bubble;
	}
}
