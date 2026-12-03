"use strict";
class PtyHost extends Window {
	static CHAR_WIDTH = 8;
	static CHAR_HEIGHT = 18;
	static DEFAULT_SCROLLBACK = 5000;

	static PALETTE = {
		black:   "#111111",
		red:     "#de382b",
		green:   "#39b54a",
		yellow:  "#e1c706",

		blue:    "#3080d8",
		magenta: "#bc3fbc",
		cyan:    "#2cb5e9",
		white:   "#cccccc",

		brightBlack:   "#888888",
		brightRed:     "#ff0000",
		brightGreen:   "#00ff00",
		brightYellow:  "#ffff00",

		brightBlue:    "#0000ff",
		brightMagenta: "#ff00ff",
		brightCyan:    "#00ffff",
		brightWhite:   "#ffffff"
	};

	static ANSI_256 = PtyHost.BuildAnsi256();

	static HexToRgb(hex) {
		hex = hex.replace("#", "");
		if (hex.length === 3) hex = hex[0]+hex[0] + hex[1]+hex[1] + hex[2]+hex[2];
		const n = parseInt(hex, 16);
		return [(n >> 16) & 255, (n >> 8) & 255, n & 255];
	}

	static BuildAnsi256() {
		const table = new Array(256);
		const ansi16 = [
			PtyHost.PALETTE.black,
			PtyHost.PALETTE.red,
			PtyHost.PALETTE.green,
			PtyHost.PALETTE.yellow,

			PtyHost.PALETTE.blue,
			PtyHost.PALETTE.magenta,
			PtyHost.PALETTE.cyan,
			PtyHost.PALETTE.white,

			PtyHost.PALETTE.brightBlack,
			PtyHost.PALETTE.brightRed,
			PtyHost.PALETTE.brightGreen,
			PtyHost.PALETTE.brightYellow,

			PtyHost.PALETTE.brightBlue,
			PtyHost.PALETTE.brightMagenta,
			PtyHost.PALETTE.brightCyan,
			PtyHost.PALETTE.brightWhite
		];
		for (let i=0; i<16; i++) table[i] = PtyHost.HexToRgb(ansi16[i]);

		const ramp = [0, 95, 135, 175, 215, 255];
		for (let i=16; i<232; i++) {
			const v = i - 16;
			table[i] = [ramp[Math.floor(v/36)], ramp[Math.floor((v%36)/6)], ramp[v%6]];
		}

		for (let i=232; i<256; i++) {
			const level = 8 + (i - 232) * 10;
			table[i] = [level, level, level];
		}

		return table;
	}

	static SPECIAL_KEYS = {
		"Enter":"\r",
		"Tab":"\t",
		"Backspace":"\x7F",
		"Escape":"\x1b",
		"ArrowUp":"\x1b[A",
		"ArrowDown":"\x1b[B",
		"ArrowRight":"\x1b[C",
		"ArrowLeft":"\x1b[D",
		"Home":"\x1b[H",
		"End":"\x1b[F",
		"Insert":"\x1b[2~",
		"Delete":"\x1b[3~",
		"PageUp":"\x1b[5~",
		"PageDown":"\x1b[6~",
		"F1":"\x1bOP",
		"F2":"\x1bOQ",
		"F3":"\x1bOR",
		"F4":"\x1bOS",
		"F5":"\x1b[15~",
		"F6":"\x1b[17~",
		"F7":"\x1b[18~",
		"F8":"\x1b[19~",
		"F9":"\x1b[20~",
		"F10":"\x1b[21~",
		"F11":"\x1b[23~",
		"F12":"\x1b[24~"
	};

	static SHIFT_KEYS = {
		"F1":"\x1B[1;2P",
		"F2":"\x1B[1;2Q",
		"F3":"\x1B[1;2R",
		"F4":"\x1B[1;2S",
		"F5":"\x1B[15;2~",
		"F6":"\x1B[17;2~",
		"F7":"\x1B[18;2~",
		"F8":"\x1B[19;2~",
		"F9":"\x1B[20;2~",
		"F10":"\x1B[21;2~",
		"F11":"\x1B[23;2~",
		"F12":"\x1B[24;2~",
		"ArrowUp":"\x1B[1;2A",
		"ArrowDown":"\x1B[1;2B",
		"ArrowRight":"\x1B[1;2C",
		"ArrowLeft":"\x1B[1;2D",
		"Home":"\x1B[1;2H",
		"End":"\x1B[1;2F",
		"Insert":"\x1B[2;2~",
		"Delete":"\x1B[3;2~",
		"PageUp":"\x1B[5;2~",
		"PageDown":"\x1B[6;2~"
	};

	static CTRL_KEYS = {
		"KeyA":"\x01",
		"KeyB":"\x02",
		"KeyC":"\x03",
		"KeyD":"\x04",
		"KeyE":"\x05",
		"KeyF":"\x06",
		"KeyG":"\x07",
		"KeyH":"\x08",
		"KeyI":"\x09",
		"KeyJ":"\x0A",
		"KeyK":"\x0B",
		"KeyL":"\x0C",
		"KeyM":"\x0D",
		"KeyN":"\x0E",
		"KeyO":"\x0F",
		"KeyP":"\x10",
		"KeyQ":"\x11",
		"KeyR":"\x12",
		"KeyS":"\x13",
		"KeyT":"\x14",
		"KeyU":"\x15",
		"KeyV":"\x16",
		"KeyW":"\x17",
		"KeyX":"\x18",
		"KeyY":"\x19",
		"KeyZ":"\x1A",
		"Backspace":"\x08",
		"ArrowUp":"\x1B[1;5A",
		"ArrowDown":"\x1B[1;5B",
		"ArrowRight":"\x1B[1;5C",
		"ArrowLeft":"\x1B[1;5D",
		"Home":"\x1B[1;5H",
		"End":"\x1B[1;5F",
		"Delete":"\x1B[3;5~",
		"PageUp":"\x1B[5;5~",
		"PageDown":"\x1B[6;5~"
	};

	static ALT_KEYS = {
		"F1":"\x1B[1;3P",
		"F2":"\x1B[1;3Q",
		"F3":"\x1B[1;3R",
		"F4":"\x1B[1;3S",
		"ArrowUp":"\x1B[1;3A",
		"ArrowDown":"\x1B[1;3B",
		"ArrowRight":"\x1B[1;3C",
		"ArrowLeft":"\x1B[1;3D"
	};

	constructor(args) {
		super();

		this.args = Object.assign({
			darkMode: false,
			host: "",
			ansi: true,
			bell: false,
			scrollback: PtyHost.DEFAULT_SCROLLBACK
		}, args);

		Window.AddCssDependencies("ptyhost.css");
		Window.AddCssDependencies("xterm/xterm.css");

		this.term = null;
		this.fitAddon = null;
		this.minimapRafId = null;
		this.ws = null;

		this.resizeAware = false;
		this.resizeWs = null;
		this.lastSentCols = -1;
		this.lastSentRows = -1;

		this.InitializeComponents();
		this.InitializeTerminal();
	}

	AfterResize() { //overrides
		super.AfterResize();
		setTimeout(()=> {
			this.FitTerminal();
			this.ResizeMinimap();
		}, WIN.ANIME_DURATION);
	}

	PopOut() { //overrides
		const popInButton = super.PopOut();
		const popInButton_onclick = popInButton.onclick;

		this.minimap.style.top = "48px";
		popInButton.parentElement.parentElement.appendChild(this.minimap);

		popInButton.onclick = ()=> {
			popInButton_onclick();
			this.minimap.style.top = "var(--pty-content-top, 76px)";
			this.win.appendChild(this.minimap);
			popInButton.onclick = popInButton_onclick;
		};
	}

	InitializeComponents() {
		const preload = document.createElement("link");
		preload.rel = "preload";
		preload.href = "mono/disconnect.svg";
		preload.as = "image";
		this.win.appendChild(preload);

		this.SetupToolbar();
		this.connectButton = this.AddToolbarButton("Connect", "mono/connect.svg?light");
		this.AddToolbarSeparator();

		this.darkModeButton = this.AddToolbarButton("Dark mode", "mono/darkmode.svg?light");
		this.bellSoundButton = this.AddToolbarButton("Bell sound", "mono/bell.svg?light");
		this.optionsButton = this.AddToolbarButton("Options", "mono/wrench.svg?light");
		this.AddToolbarSeparator();

		this.sendKeyButton = this.AddToolbarButton("Send key", "mono/keyboard.svg?light");
		this.copyButton = this.AddToolbarButton("Copy", "mono/copy.svg?light");
		this.pasteButton = this.AddToolbarButton("Paste", "mono/clipboard.svg?light");
		this.AddToolbarSeparator();
		this.SetupFind();

		this.darkModeButton.style.borderBottom = this.args.darkMode ? "3px solid rgb(192,192,192)" : "none";
		this.bellSoundButton.style.borderBottom = this.args.bell ? "3px solid rgb(192,192,192)" : "none";

		this.darkModeButton.style.display = "none";
		this.bellSoundButton.style.display = "none";

		this.copyButton.disabled = true;

		this.win.style.containerType = "inline-size";

		this.content.classList.add("pty-content");
		this.win.style.colorScheme = this.args.darkMode ? "dark" : "inherit";

		this.statusBox = document.createElement("div");
		this.statusBox.className = "pty-status-box";
		this.statusBox.textContent = "Connecting...";

		this.content.onclick = ()=> this.term?.focus();
		this.content.onfocus = ()=> { this.BringToFront(); this.term?.focus(); };

		this.connectButton.onclick   = ()=> this.ConnectDialog(this.args.host);
		this.darkModeButton.onclick  = ()=> this.ToggleDarkMode();
		this.bellSoundButton.onclick = ()=> this.ToggleBell();
		this.optionsButton.onclick   = ()=> this.OptionsDialog();
		this.sendKeyButton.onclick   = ()=> this.CustomKeyDialog();
		this.copyButton.onclick      = ()=> this.TextToClipboard();
		this.pasteButton.onclick     = ()=> this.TextFromClipboard();

		this.minimap = document.createElement("div");
		this.minimap.className = "pty-minimap";

		this.minimapCanvas = document.createElement("canvas");
		this.minimapCanvas.className = "pty-minimap-canvas";

		this.minimapViewport = document.createElement("div");
		this.minimapViewport.className = "pty-minimap-viewport";

		this.minimap.appendChild(this.minimapCanvas);
		this.minimap.appendChild(this.minimapViewport);
		this.win.appendChild(this.minimap);

		const syncContentTop = ()=> this.win.style.setProperty("--pty-content-top", this.content.style.top || "76px");
		syncContentTop();
		new MutationObserver(syncContentTop).observe(this.content, { attributes:true, attributeFilter:["style"] });

		this.minimap.onmousedown = event=> {
			if (event.buttons !== 1) return;
			event.preventDefault();
			event.stopPropagation();
			this.MinimapSeek(event);

			const onMove = e=> {
				e.preventDefault();
				this.MinimapSeek(e);
			};

			const onUp = ()=> {
				document.removeEventListener("mousemove", onMove);
				document.removeEventListener("mouseup", onUp);
			};

			document.addEventListener("mousemove", onMove);
			document.addEventListener("mouseup", onUp);
		};

		this.minimap.onwheel = event=> {
			if (!this.term) return;
			this.term.scrollLines(Math.sign(event.deltaY) * 3);
		};
	}

	SetupFind() {
		const findButton = this.AddToolbarButton(null, "mono/search.svg?light");
		findButton.tabIndex = "-1";
		findButton.style.overflow = "hidden";
		findButton.style.backgroundPosition = "2px center";

		const findInput = document.createElement("input");
		findInput.type = "text";
		findButton.appendChild(findInput);

		this.findInput = findInput;
		this.findMatches = [];
		this.findIndex = -1;

		findButton.onfocus = ()=> findInput.focus();

		findInput.onfocus = ()=> { findButton.style.width = "200px"; };
		findInput.onblur  = ()=> { if (findInput.value.length === 0) findButton.style.width = "36px"; };

		findInput.oninput = ()=> {
			findInput.parentElement.style.borderBottom = findInput.value.length === 0 ? "none" : "#c0c0c0 solid 2px";
			this.SearchTerminal(findInput.value);
		};

		findInput.ondblclick = event=> {
			if (event.layerX > 36) return;
			findInput.value = "";
			findInput.oninput();
		};

		findInput.onkeydown = event=> {
			if (event.key === "Escape") {
				findInput.value = "";
				findInput.oninput();
				findInput.blur();
			}
			else if (event.code === "KeyF" && event.ctrlKey) {
				event.preventDefault();
			}
			else if (event.key === "Enter") {
				event.preventDefault();
				this.FindNext(event.shiftKey ? -1 : 1);
			}
		};

		return findInput;
	}

	SearchTerminal(query) {
		this.findMatches = [];
		this.findIndex = -1;
		this.term?.clearSelection();

		if (!this.term || !query) {
			this.UpdateFindStatus();
			return;
		}

		const needle = query.toLowerCase();
		const buffer = this.term.buffer.active;

		for (let y = 0; y < buffer.length; y++) {
			const line = buffer.getLine(y);
			if (!line) continue;

			const text = line.translateToString(true).toLowerCase();

			let fromIndex = 0;
			let index;
			while ((index = text.indexOf(needle, fromIndex)) !== -1) {
				this.findMatches.push({ line: y, column: index, length: needle.length });
				fromIndex = index + needle.length;
			}
		}

		if (this.findMatches.length > 0) {
			this.findIndex = 0;
			this.GoToMatch();
		}

		this.UpdateFindStatus();
	}

	FindNext(direction) {
		if (this.findMatches.length === 0) return;
		this.findIndex = (this.findIndex + direction + this.findMatches.length) % this.findMatches.length;
		this.GoToMatch();
		this.UpdateFindStatus();
	}

	GoToMatch() {
		if (!this.term || this.findIndex < 0) return;
		const match = this.findMatches[this.findIndex];

		this.term.scrollToLine(Math.max(0, match.line - Math.floor(this.term.rows / 2)));
		this.term.select(match.column, match.line, match.length);
	}

	UpdateFindStatus() {
		if (!this.findInput) return;

		if (this.findInput.value.length === 0) {
			this.findInput.parentElement.removeAttribute("tip-below");
			return;
		}

		const label = this.findMatches.length === 0 ? "No results" : `${this.findIndex + 1}/${this.findMatches.length}`;
		this.findInput.parentElement.setAttribute("tip-below", label);
	}

	InitializeTerminal() {
		const TerminalCtor = window.Terminal;
		if (!TerminalCtor) {
			console.error("xterm.js is not loaded (window.Terminal is undefined).");
			return;
		}

		this.term = new TerminalCtor({
			fontFamily: "monospace",
			fontSize: 15,
			scrollback: this.GetScrollbackLimit(),
			allowTransparency: true,
			cursorStyle: "bar",
			cursorBlink: true,
			convertEol: true,
			theme: this.BuildTheme(),
			linkHandler: { activate: (event, uri)=> this.ConfirmOpenLink(uri) }
		});

		const FitCtor = window.FitAddon && (window.FitAddon.FitAddon || window.FitAddon);
		if (FitCtor) {
			this.fitAddon = new FitCtor();
			this.term.loadAddon(this.fitAddon);
		}

		const LinksCtor = window.WebLinksAddon && (window.WebLinksAddon.WebLinksAddon || window.WebLinksAddon);
		if (LinksCtor) {
			this.term.loadAddon(new LinksCtor((event, uri)=> this.ConfirmOpenLink(uri)));
		}

		this.term.onData(data=> this.SendToWs(data));
		this.term.onBinary(data=> this.SendToWs(data));

		this.term.onBell(()=> {
			this.ShakeCursor();
			if (this.args.bell) UI.PlayBeepSound();
		});

		this.term.onTitleChange(title=> {
			if (this.args.host && this.args.host.length > 0) {
				this.SetTitle(`${this.args.host} - ${title}`);
			}
			else {
				this.SetTitle(title);
			}
		});

		this.term.onResize(()=> {
			this.UpdateMinimap();
			this.SendResize();
		});
		this.term.onScroll(()=> this.UpdateMinimap());
		this.term.onRender(()=> this.UpdateMinimap());

		this.term.onSelectionChange(()=> {
			this.copyButton.disabled = !this.term?.hasSelection();
		});

		this.term.attachCustomKeyEventHandler(event=> {
			if (!event.ctrlKey || !event.shiftKey || event.altKey || event.metaKey) return true;
			if (event.code !== "KeyC" && event.code !== "KeyV" && event.code !== "KeyF") return true;

			event.preventDefault();
			if (event.type === "keydown" && !event.repeat) {
				switch (event.code) {
				case "KeyC":
					this.TextToClipboard();
					break;

				case "KeyV":
					if (!this.pasteButton.disabled) this.TextFromClipboard();
					break;

				case "KeyF":
					this.findInput.focus();
					break;
				}
			}
			return false;
		});

		requestAnimationFrame(()=> {
			if (!this.term) return;
			this.term.open(this.content);
			this.defaultElement = this.term.textarea;
			if (WIN.focused === this && !this.content.inert) this.term.focus();

			this.FitTerminal();
			this.ResizeMinimap();

			setTimeout(()=> {
				this.FitTerminal();
				this.ResizeMinimap();
			}, WIN.ANIME_DURATION + 50);
		});

		this.colorSchemeMedia = window.matchMedia("(prefers-color-scheme: dark)");
		this.colorSchemeMediaListener = ()=> this.RefreshTheme();
		this.colorSchemeMedia.addEventListener("change", this.colorSchemeMediaListener);

		this.rootSchemeObserver = new MutationObserver(()=> this.RefreshTheme());
		this.rootSchemeObserver.observe(document.documentElement, {attributes:true, attributeFilter:["style"]});
	}

	BuildTheme() {
		const accent = getComputedStyle(document.documentElement).getPropertyValue("--clr-accent").trim();
		return Object.assign({
			background: "transparent",
			foreground: this.ResolveColor("light-dark(#202020, #e0e0e0)"),
			cursor: accent,
			cursorAccent: this.ResolveColor("light-dark(#ffffff, #1a1a1a)"),
			selectionBackground: "rgb(127,127,127)"
		}, PtyHost.PALETTE);
	}

	ResolveColor(cssValue) {
		const probe = this.content;
		const previous = probe.style.color;
		probe.style.color = cssValue;
		const resolved = getComputedStyle(probe).color;
		probe.style.color = previous;
		return resolved;
	}

	ConfirmOpenLink(uri) {
		let url;
		try {
			url = new URL(uri);
		}
		catch {
			return;
		}
		if (url.protocol !== "http:" && url.protocol !== "https:") return;

		const okButton = this.ConfirmBox(`Do you want to open this link?\n${url.href}`, false, "mono/link.svg");
		if (!okButton) return;

		okButton.addEventListener("click", ()=> {
			(this.popOutWindow ?? window).open(url.href, "_blank", "noopener,noreferrer");
		});
	}

	FitTerminal() {
		if (!this.term || !this.fitAddon) return;
		if (this.content.clientWidth === 0 || this.content.clientHeight === 0) return;
		try {
			this.fitAddon.fit();
		}
		catch (ex) {
			console.warn("xterm fit failed:", ex);
		}
		this.SendResize();
	}

	SendToWs(data) {
		if (!this.ws || this.ws.readyState !== 1) return;
		this.ws.send(data);
	}

	SendResize() {
		if (!this.resizeAware || !this.term) return;
		if (!this.ws || this.ws.readyState !== 1) return;

		if (this.ws !== this.resizeWs) {
			this.resizeWs = this.ws;
			this.lastSentCols = -1;
			this.lastSentRows = -1;
		}

		const cols = this.term.cols;
		const rows = this.term.rows;
		if (cols === this.lastSentCols && rows === this.lastSentRows) return;

		this.lastSentCols = cols;
		this.lastSentRows = rows;

		try {
			this.ws.send(JSON.stringify({cols, rows}));
		}
		catch {}
	}

	Close() { //overrides
		if (this.ws !== null) this.ws.close();
		if (this.colorSchemeMedia) {
			this.colorSchemeMedia.removeEventListener("change", this.colorSchemeMediaListener);
			this.colorSchemeMedia = null;
		}
		if (this.rootSchemeObserver) {
			this.rootSchemeObserver.disconnect();
			this.rootSchemeObserver = null;
		}
		if (this.term) {
			try { this.term.dispose(); } catch {}
			this.term = null;
		}
		super.Close();
	}

	ConnectDialog(target="", isNew=false) {} //overridable

	ToggleDarkMode() {
		this.args.darkMode = !this.args.darkMode;
		this.darkModeButton.style.borderBottom = this.args.darkMode ? "3px solid rgb(192,192,192)" : "none";
		this.win.style.colorScheme = this.args.darkMode ? "dark" : "inherit";
		this.RefreshTheme();
	}

	RefreshTheme() {
		if (!this.term) return;
		this.term.options.theme = this.BuildTheme();
	}

	ToggleBell() {
		this.args.bell = !this.args.bell;
		this.bellSoundButton.style.borderBottom = this.args.bell ? "3px solid rgb(192,192,192)" : "none";
	}

	OptionsDialog() {
		const dialog = this.DialogBox("260px");
		if (dialog === null) return;

		const {okButton, innerBox} = dialog;

		innerBox.style.padding = "20px";
		innerBox.parentElement.style.maxWidth = "480px";
		innerBox.parentElement.parentElement.onclick = event=> { event.stopPropagation(); };

		const darkModeToggle = this.CreateToggle("Force dark mode", this.args.darkMode, innerBox);
		innerBox.appendChild(document.createElement("br"));
		innerBox.appendChild(document.createElement("br"));

		const bellToggle = this.CreateToggle("Play bell sound", this.args.bell, innerBox);
		innerBox.appendChild(document.createElement("br"));
		innerBox.appendChild(document.createElement("br"));

		const ansiToggle = this.CreateToggle("Escape ANSI codes", this.args.ansi, innerBox);
		innerBox.appendChild(document.createElement("br"));
		innerBox.appendChild(document.createElement("br"));

		const scrollbackLabel = document.createElement("div");
		scrollbackLabel.style.display = "inline-block";
		scrollbackLabel.style.minWidth = "140px";
		scrollbackLabel.textContent = "Scroll-back limit:";
		innerBox.appendChild(scrollbackLabel);

		const scrollbackInput = document.createElement("input");
		scrollbackInput.type = "number";
		scrollbackInput.min = "0";
		scrollbackInput.step = "100";
		scrollbackInput.style.width = "96px";
		scrollbackInput.value = `${this.GetScrollbackLimit()}`;
		innerBox.appendChild(scrollbackInput);

		const scrollbackSuffix = document.createElement("span");
		scrollbackSuffix.textContent = " lines";
		scrollbackSuffix.style.marginLeft = "8px";
		innerBox.appendChild(scrollbackSuffix);

		okButton.onclick = ()=> {
			const scrollback = Number.parseInt(scrollbackInput.value, 10);

			this.args.darkMode = darkModeToggle.checkbox.checked;
			this.args.ansi = ansiToggle.checkbox.checked;
			this.args.bell = bellToggle.checkbox.checked;
			this.args.scrollback = Number.isNaN(scrollback) ? PtyHost.DEFAULT_SCROLLBACK : Math.max(0, scrollback);
			dialog.Close();

			this.win.style.colorScheme = this.args.darkMode ? "dark" : "inherit";

			if (this.term) {
				this.term.options.scrollback = this.args.scrollback;
			}
			this.RefreshTheme();

			this.darkModeButton.style.borderBottom = this.args.darkMode ? "3px solid rgb(192,192,192)" : "none";
			this.bellSoundButton.style.borderBottom = this.args.bell ? "3px solid rgb(192,192,192)" : "none";

			this.UpdateMinimap();
			this.term?.focus();
		};

		setTimeout(()=>darkModeToggle.label.focus(), 200);
	}

	CustomKeyDialog() {
		const dialog = this.DialogBox("180px");
		if (dialog === null) return;

		const {okButton, innerBox} = dialog;

		okButton.value = "Send";

		innerBox.style.padding = "20px";
		innerBox.parentElement.style.maxWidth = "400px";
		innerBox.parentElement.parentElement.onclick = event=> { event.stopPropagation(); };

		const keyLabel = document.createElement("div");
		keyLabel.style.display = "inline-block";
		keyLabel.style.minWidth = "50px";
		keyLabel.textContent = "Key:";
		innerBox.appendChild(keyLabel);

		const keyInput = document.createElement("select");
		keyInput.style.width = "150px";
		innerBox.appendChild(keyInput);

		innerBox.appendChild(document.createElement("br"));
		innerBox.appendChild(document.createElement("br"));

		const shift = this.CreateToggle("Shift", false, innerBox);
		const ctrl = this.CreateToggle("Ctrl", false, innerBox);
		const alt = this.CreateToggle("Alt", false, innerBox);

		shift.label.style.margin = "4px 1px";
		ctrl.label.style.margin = "4px 1px";
		alt.label.style.margin = "4px 1px";

		const ListKeys = ()=> {
			let set;
			if (shift.checkbox.checked) {
				set = PtyHost.SHIFT_KEYS;
			}
			else if (ctrl.checkbox.checked) {
				set = PtyHost.CTRL_KEYS;
			}
			else if (alt.checkbox.checked) {
				set = PtyHost.ALT_KEYS;
			}
			else {
				set = PtyHost.SPECIAL_KEYS;
			}

			keyInput.textContent = "";

			for (let key in set) {
				const option = document.createElement("option");
				option.value = set[key];
				option.textContent = key;
				keyInput.appendChild(option);
			}
		};

		shift.checkbox.onchange = ()=> {
			if (shift.checkbox.checked) {
				ctrl.checkbox.checked = false;
				alt.checkbox.checked = false;
			}
			ListKeys();
		};

		ctrl.checkbox.onchange = ()=> {
			if (ctrl.checkbox.checked) {
				shift.checkbox.checked = false;
				alt.checkbox.checked = false;
			}
			ListKeys();
		};

		alt.checkbox.onchange = ()=> {
			if (alt.checkbox.checked) {
				shift.checkbox.checked = false;
				ctrl.checkbox.checked = false;
			}
			ListKeys();
		};

		keyInput.onkeydown = event=> {
			if (event.key === "Enter" && !okButton.disabled) {
				dialog.okButton.click();
			}
		};

		okButton.onclick = ()=> {
			dialog.Close();
			this.SendToWs(keyInput.value);
			this.term?.focus();
		};

		ListKeys();
		setTimeout(()=>keyInput.focus(), 200);
	}

	async TextToClipboard() {
		if (!this.term || !this.term.hasSelection()) return;

		try {
			await navigator.clipboard.writeText(this.term.getSelection());
		}
		catch (ex) {
			this.ConfirmBox(ex, true, "mono/error.svg");
			return;
		}

		this.term.focus();
	}

	async TextFromClipboard() {
		let text = null;
		try {
			text = await navigator.clipboard.readText();
		}
		catch (ex) {
			this.ConfirmBox(ex, true, "mono/error.svg");
			return;
		}

		if (text === null || text.length === 0) return;

		if (this.term) {
			this.term.paste(text);
			this.term.focus();
		}
	}

	//Once a session is connected: its output comes as text, the gateway's own messages as binary, such as whether an A.R.E.S. response
	//works in the session now.
	//connection is what the window is connected to, for the user to attach it to an A.R.E.S. message: {tool, target}, such as
	//{tool:"ssh_session", target:"root@10.0.0.1"}.
	AttachSession(ws, connection) {
		ws.binaryType = "arraybuffer";
		this.sessionSocket = ws;
		this.sessionConnection = connection;

		ws.onmessage = event=> {
			if (typeof event.data === "string") {
				this.HandleMessage(event.data);
				return;
			}

			try {
				const message = JSON.parse(new TextDecoder().decode(event.data));
				if (message.ares === "control") this.SetAresControl(message.controlled === true);
			}
			catch {}
		};

		//a reconnect's new session is not the old one's to clear
		ws.addEventListener("close", ()=> {
			if (this.sessionSocket !== ws) return;
			this.sessionSocket = null;
			this.SetAresControl(false);
		});
	}

	//What the window is connected to, for the user to attach it to an A.R.E.S. message: the tool that works in it and its target.
	//Null while it is not connected.
	AresConnection() {
		return this.sessionSocket?.readyState === WebSocket.OPEN ? this.sessionConnection : null;
	}

	HandleMessage(data) {
		if (!this.term || data.length === 0) return;

		this.SendResize();

		if (this.args.ansi) {
			this.term.write(data);
		}
		else {
			this.term.write(PtyHost.ToRawView(data));
		}
	}

	static ToRawView(data) {
		let out = "";
		for (const ch of data) {
			if (ch === "\n" || ch === "\r" || ch === "\t") {
				out += ch;
				continue;
			}

			const code = ch.charCodeAt(0);
			if (code < 0x20) {
				out += "^" + String.fromCharCode(code + 0x40);
			}
			else if (code === 0x7f) {
				out += "^?";
			}
			else {
				out += ch;
			}
		}
		return out;
	}

	GetScrollbackLimit() {
		const value = Number.parseInt(this.args.scrollback ?? this.args.historyLimit ?? PtyHost.DEFAULT_SCROLLBACK, 10);
		return Number.isNaN(value) ? PtyHost.DEFAULT_SCROLLBACK : Math.max(0, value);
	}

	ResizeMinimap() {
		const h = this.minimap.clientHeight;
		const w = this.minimap.clientWidth;
		if (h === 0 || w === 0) return;
		this.minimapCanvas.width  = w;
		this.minimapCanvas.height = h;
		this.DrawMinimap();
	}

	UpdateMinimap() {
		if (!this.minimapCanvas || this.minimapRafId) return;
		this.minimapRafId = requestAnimationFrame(()=> {
			this.minimapRafId = null;
			this.DrawMinimap();
		});
	}

	static DEFAULT_INK = [216, 216, 216];

	static GetCellInkColor(cell) {
		const useBg = cell.isInverse();

		if (useBg) {
			if (cell.isBgRGB())     return PtyHost.Rgb24ToArray(cell.getBgColor());
			if (cell.isBgPalette()) return PtyHost.ANSI_256[cell.getBgColor()] ?? PtyHost.DEFAULT_INK;
			return PtyHost.DEFAULT_INK;
		}

		if (cell.isFgRGB())     return PtyHost.Rgb24ToArray(cell.getFgColor());
		if (cell.isFgPalette()) return PtyHost.ANSI_256[cell.getFgColor()] ?? PtyHost.DEFAULT_INK;
		return PtyHost.DEFAULT_INK;
	}

	static Rgb24ToArray(n) {
		return [(n >> 16) & 255, (n >> 8) & 255, n & 255];
	}

	DrawMinimap() {
		const canvas = this.minimapCanvas;
		const cw = canvas.width;
		const ch = canvas.height;
		if (cw === 0 || ch === 0 || !this.term) return;

		const buffer = this.term.buffer.active;
		const rows = this.term.rows;
		const totalLines = Math.max(1, buffer.length);
		const totalMinimapH = totalLines * 2;
		const viewportTop = buffer.viewportY;
		const maxTop = Math.max(1, totalLines - rows);

		let minimapOffset = 0;
		if (totalMinimapH > ch) {
			const ratio = viewportTop / maxTop;
			minimapOffset = ratio * (totalMinimapH - ch);
		}

		const ctx = canvas.getContext("2d");
		const imageData = ctx.createImageData(cw, ch);
		const data = imageData.data;

		for (let i=0; i<data.length; i+=4) {
			data[i] = 96; data[i+1] = 96; data[i+2] = 96; data[i+3] = 255;
		}

		const firstLine = Math.max(0, Math.floor(minimapOffset / 2));
		const lastLine  = Math.min(totalLines - 1, firstLine + Math.ceil(ch / 2) + 1);
		const columns   = Math.min(this.term.cols, cw);

		for (let y=firstLine; y<=lastLine; y++) {
			const line = buffer.getLine(y);
			if (!line) continue;

			const text = line.translateToString(false);
			if (!text || text.trim().length === 0) continue;

			const py = Math.round(y * 2 - minimapOffset);

			for (let x=0; x<columns; x+=2) {
				const cell = line.getCell(x);
				if (!cell) continue;

				const chars = cell.getChars();
				if (!chars || chars === " " || cell.isInvisible()) continue; //no ink to draw

				const [r,g,b] = PtyHost.GetCellInkColor(cell);

				for (let dy=0; dy<2; dy++) {
					const row = py + dy;
					if (row < 0 || row >= ch) continue;

					const idx = (row * cw + x) * 4;
					data[idx+0] = data[idx+4] = r;
					data[idx+1] = data[idx+5] = g;
					data[idx+2] = data[idx+6] = b;
					data[idx+3] = 255;
					data[idx+7] = 168;
				}
			}
		}

		ctx.putImageData(imageData, 0, 0);

		const sliderH   = this.GetMinimapSliderHeight();
		const sliderTop = Math.max(0, Math.min(ch - sliderH, Math.round(viewportTop * 2 - minimapOffset)));

		this.minimapViewport.style.top    = `${sliderTop}px`;
		this.minimapViewport.style.height = `${sliderH}px`;
	}

	GetMinimapSliderHeight() {
		if (!this.term) return 4;
		return Math.max(4, Math.round(this.term.rows * 2));
	}

	MinimapSeek(e) {
		if (!this.term) return;

		const rect = this.minimap.getBoundingClientRect();
		const sliderH = this.GetMinimapSliderHeight();
		const buffer = this.term.buffer.active;
		const rows = this.term.rows;
		const totalLines = Math.max(1, buffer.length);
		const maxTop = Math.max(0, totalLines - rows);
		const totalMinimapH = totalLines * 2;

		const sliderTop = e.clientY - rect.top - sliderH / 2;

		let targetTop;
		if (totalMinimapH <= rect.height) {
			targetTop = Math.round(sliderTop / 2);
		}
		else {
			const ratio = sliderTop / Math.max(1, rect.height - sliderH);
			targetTop = Math.round(ratio * maxTop);
		}

		this.term.scrollToLine(Math.min(maxTop, Math.max(0, targetTop)));
	}

	ShakeCursor() {
		const root = this.term?.element;
		if (!root) return;

		root.classList.remove("pty-bell");
		void root.offsetWidth; //force reflow so repeated bells restart the animation
		root.classList.add("pty-bell");

		clearTimeout(this.bellShakeTimer);
		this.bellShakeTimer = setTimeout(()=> root.classList.remove("pty-bell"), 400);
	}

}

class TerminalRecording extends PtyHost {
	static SPEED_STEPS = [.5, 1, 2, 4, 8, 16];

	constructor(args) {
		super(args ?? {});

		Window.AddCssDependencies("recordingplayback.css");

		this.AddToolbarSeparator();
		this.AddSendToChatButton();

		this.connectButton.disabled = true;
		this.sendKeyButton.disabled = true;
		this.pasteButton.disabled = true;

		if (this.term) {
			this.term.options.disableStdin = true;

			this.term.options.cursorBlink = false;
			this.term.options.cursorInactiveStyle = this.term.options.cursorStyle;
		}

		this.meta = null;
		this.durationMs = 0;
		this.currentMs = 0;
		this.playing = true;
		this.speed = 1;
		this.ended = false;

		this.controlSocket = null;

		this.SetTitle("Session recording");
		this.SetIcon("mono/playback.svg");

		this.content.style.bottom = "72px";

		this.timelineBox = document.createElement("div");
		this.timelineBox.className = "vr-timeline";
		this.win.appendChild(this.timelineBox);

		this.timeLabel = document.createElement("div");
		this.timeLabel.className = "vr-time";
		this.timeLabel.textContent = "00:00 / 00:00";
		this.timelineBox.appendChild(this.timeLabel);

		this.speedLabel = document.createElement("div");
		this.speedLabel.className = "vr-speed-label";
		this.timelineBox.appendChild(this.speedLabel);

		this.track = document.createElement("div");
		this.track.className = "vr-track";
		this.track.style.cursor = "pointer";
		this.timelineBox.appendChild(this.track);

		this.progress = document.createElement("div");
		this.progress.className = "vr-progress";
		this.track.appendChild(this.progress);

		this.playhead = document.createElement("div");
		this.playhead.className = "vr-playhead";
		this.track.appendChild(this.playhead);

		this.track.addEventListener("pointerdown", event=> this.SeekFromClientX(event.clientX));

		const controlsRow = document.createElement("div");
		controlsRow.className = "vr-controls";
		this.timelineBox.appendChild(controlsRow);

		this.playPauseButton = document.createElement("button");
		this.playPauseButton.className = "vr-button";
		this.playPauseButton.style.backgroundImage = "url(mono/pause.svg)";
		this.timelineBox.appendChild(this.playPauseButton);

		this.rewindButton = document.createElement("button");
		this.rewindButton.className = "vr-button";
		this.rewindButton.style.backgroundImage = "url(mono/rewind.svg)";
		this.rewindButton.style.right = "40px";
		this.timelineBox.appendChild(this.rewindButton);

		this.fastForwardButton = document.createElement("button");
		this.fastForwardButton.className = "vr-button";
		this.fastForwardButton.style.backgroundImage = "url(mono/fastforward.svg)";
		this.fastForwardButton.style.right = "8px";
		this.timelineBox.appendChild(this.fastForwardButton);

		this.rewindButton.onclick      = ()=> this.StepSpeed(-1);
		this.playPauseButton.onclick   = ()=> this.ended ? this.RestartPlayback() : this.TogglePlayback();
		this.fastForwardButton.onclick = ()=> this.StepSpeed(1);

		this.UpdateSpeedDisplay();

		this._tickHandle = setInterval(()=> this.UpdateClockDisplay(), 200);

		this.Load();
	}

	async Load() {
		this.statusBox.style.display = "initial";
		this.statusBox.style.backgroundImage = "url(mono/connect.svg)";
		this.statusBox.textContent = "Loading recording...";
		this.content.appendChild(this.statusBox);

		let meta;
		try {
			const response = await fetch(`/recordings/meta?protocol=${encodeURIComponent(this.args.protocol)}&id=${encodeURIComponent(this.args.recordingId)}`);
			if (response.status !== 200) LOADER.HttpErrorHandler(response.status);
			meta = await response.json();
			if (meta.error) throw meta.error;
		}
		catch (ex) {
			this.statusBox.textContent = "Failed to load recording";
			return;
		}

		this.meta = meta;
		this.durationMs = meta.durationMs || 0;
		this.args.host = meta.host;

		this.SetTitle(`${this.ProtocolLabel(meta.protocol)} recording - ${meta.host} (${new Date(meta.start).toLocaleString()})`);

		this.ConnectPlayback(0);
	}

	ProtocolLabel(protocol) {
		switch (protocol) {
		case "ssh":      return "SSH";
		case "telnet":   return "Telnet";
		case "winrm":    return "Remote shell";
		case "serial":   return "Serial console";
		case "terminal": return "Terminal";
		default:         return "Session";
		}
	}

	ConnectPlayback(startMs) {
		this.TeardownPlayback();

		this.currentMs = startMs;
		this.ended = false;
		this.term?.reset();

		this.statusBox.style.display = "initial";
		this.statusBox.style.backgroundImage = "url(mono/connect.svg)";
		this.statusBox.textContent = "Loading recording...";
		this.content.appendChild(this.statusBox);

		const wsUrl = `${KEEP.isSecure ? "wss" : "ws"}://${window.location.host}/ws/recordingplayback?protocol=${encodeURIComponent(this.args.protocol)}&id=${encodeURIComponent(this.args.recordingId)}&t=${Math.round(startMs)}`;
		const controlSocket = new WebSocket(wsUrl);
		controlSocket.binaryType = "arraybuffer";
		this.controlSocket = controlSocket;

		const decoder = new TextDecoder("utf-8");

		controlSocket.onopen = ()=> {
			if (this.controlSocket !== controlSocket) return;
			this.statusBox.style.display = "none";

			if (!this.playing) {
				controlSocket.send(JSON.stringify({ cmd: "pause" }));
			}
		};

		controlSocket.onclose = ()=> {
			if (this.controlSocket !== controlSocket) return;

			this.playing = false;
			this.ended = true;
			this.playPauseButton.style.backgroundImage = "url(mono/play.svg)";

			this.currentMs = this.durationMs;
			this.UpdateClockDisplay();
		};

		controlSocket.onerror = ()=> {};

		controlSocket.onmessage = e=> {
			if (this.controlSocket !== controlSocket) return;
			if (typeof e.data === "string") return;
			this.HandleMessage(decoder.decode(e.data));
		};
	}

	TeardownPlayback() {
		if (this.controlSocket) {
			try { this.controlSocket.close(); } catch { /* already closed */ }
			this.controlSocket = null;
		}
	}

	SendControl(obj) {
		if (this.controlSocket && this.controlSocket.readyState === WebSocket.OPEN) {
			this.controlSocket.send(JSON.stringify(obj));
		}
	}

	TogglePlayback() {
		this.playing = !this.playing;
		this.SendControl({ cmd: this.playing ? "play" : "pause" });
		this.playPauseButton.style.backgroundImage = this.playing ? "url(mono/pause.svg)" : "url(mono/play.svg)";
	}

	RestartPlayback() {
		this.playing = true;
		this.playPauseButton.style.backgroundImage = "url(mono/pause.svg)";
		this.ConnectPlayback(0);
	}

	StepSpeed(direction) {
		const steps = TerminalRecording.SPEED_STEPS;
		const index = steps.indexOf(this.speed);
		const nextIndex = Math.min(steps.length - 1, Math.max(0, index + direction));
		if (nextIndex === index) return;

		this.speed = steps[nextIndex];
		this.SendControl({ cmd: "speed", x: this.speed });
		this.UpdateSpeedDisplay();
	}

	UpdateSpeedDisplay() {
		const steps = TerminalRecording.SPEED_STEPS;
		this.speedLabel.textContent = this.speed === 1 ? "" : `${this.speed}x`;
		this.rewindButton.disabled = this.speed <= steps[0];
		this.fastForwardButton.disabled = this.speed >= steps[steps.length - 1];
	}

	SeekFromClientX(clientX) {
		if (!this.durationMs) return;

		const rect = this.track.getBoundingClientRect();
		const ratio = Math.min(1, Math.max(0, (clientX - rect.left) / rect.width));

		this.ConnectPlayback(ratio * this.durationMs);
		this.UpdateClockDisplay();
	}

	UpdateClockDisplay() {
		if (!this.durationMs) return;

		if (this.playing) {
			this.currentMs = Math.min(this.durationMs, this.currentMs + 200 * this.speed);
		}

		const ratio = Math.min(1, this.currentMs / this.durationMs);
		this.progress.style.width = `${ratio * 100}%`;
		this.playhead.style.left = `${ratio * 100}%`;
		this.timeLabel.textContent = `${this.FormatTime(this.currentMs)} / ${this.FormatTime(this.durationMs)}`;
	}

	FormatTime(ms) {
		const totalSeconds = Math.floor(ms / 1000);
		const minutes = Math.floor(totalSeconds / 60);
		const seconds = totalSeconds % 60;
		return `${minutes.toString().padStart(2, "0")}:${seconds.toString().padStart(2, "0")}`;
	}

	AfterResize() { //overrides
		this.content.style.bottom = "72px";
		super.AfterResize();
	}

	Close() { //overrides
		clearInterval(this._tickHandle);
		this.TeardownPlayback();
		super.Close();
	}
}
