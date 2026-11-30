"use strict";
class Log extends Window {
	constructor(args) {
		super();

		this.args = args ? args : {
			autoScroll: true,
			opaque: true,
			onTop: false
		};

		this.last = null;
		this.hasEnded = false;
		this.isLoading = false;

		Window.AddCssDependencies("list.css");

		this.SetTitle("Log");
		this.SetIcon("mono/log.svg");

		this.listTitle = document.createElement("div");
		this.listTitle.className = "list-title";
		this.listTitle.textContent = `${"Date".padEnd(23)} ${"Category".padEnd(19)} ${"Origin".padEnd(23)} ${"Action"}`;
		this.listTitle.style.borderRadius = "4px 4px 0 0 ";
		this.listTitle.style.fontFamily = "monospace";
		this.listTitle.style.lineHeight = "32px";
		this.listTitle.style.paddingLeft = "28px";
		this.listTitle.style.whiteSpace = "pre-wrap";
		this.listTitle.style.overflow = "hidden";
		this.content.appendChild(this.listTitle);

		this.list = document.createElement("div");
		this.list.className = "no-results";
		this.list.style.fontFamily = "monospace";
		this.list.style.position = "absolute";
		this.list.style.left = "0px";
		this.list.style.right = "0px";
		this.list.style.top = "31px";
		this.list.style.bottom = "28px";
		this.list.style.color = "var(--clr-dark)";
		this.list.style.backgroundColor = "var(--clr-pane)";
		this.list.style.overflowX = "hidden";
		this.list.style.overflowY = "scroll";
		this.list.style.userSelect = "text";
		this.content.appendChild(this.list);

		this.options = document.createElement("div");
		this.options.style.position = "absolute";
		this.options.style.bottom = "0px";
		this.options.style.left = "0px";
		this.options.style.right = "0px";
		this.options.style.height = "24px";
		this.options.style.overflow = "hidden";
		this.content.appendChild(this.options);

		const autoScrollBox = document.createElement("div");
		autoScrollBox.style.display = "inline-block";
		autoScrollBox.style.paddingRight = "32px";
		autoScrollBox.style.paddingBottom = "8px";
		this.options.appendChild(autoScrollBox);
		this.autoScrollCheckbox = this.CreateToggle("Auto-scroll", this.args.autoScroll, autoScrollBox).checkbox;

		this.opaqueBox = document.createElement("div");
		this.opaqueBox.style.display = "inline-block";
		this.opaqueBox.style.paddingRight = "32px";
		this.opaqueBox.style.paddingBottom = "8px";
		this.options.appendChild(this.opaqueBox);
		this.opaqueCheckbox = this.CreateToggle("Opaque", this.args.opaque, this.opaqueBox).checkbox;

		this.onTopBox = document.createElement("div");
		this.onTopBox.style.display = "inline-block";
		this.onTopBox.style.paddingRight = "32px";
		this.onTopBox.style.paddingBottom = "8px";
		this.options.appendChild(this.onTopBox);
		this.onTopCheckbox = this.CreateToggle("Always on top", this.args.onTop, this.onTopBox).checkbox;

		this.autoScrollCheckbox.onchange = ()=> {
			this.args.autoScroll = this.autoScrollCheckbox.checked;
		};

		this.opaqueCheckbox.onchange = ()=> {
			this.args.opaque = this.opaqueCheckbox.checked;
			this.SetOpaque(this.opaqueCheckbox.checked);
		};

		this.onTopCheckbox.onchange = ()=> {
			this.args.onTop = this.onTopCheckbox.checked;
			this.SetOnTop(this.onTopCheckbox.checked);
		};

		this.list.onwheel = event=> this.Log_onwheel(event);
		this.list.onscroll = event=> this.Log_onscroll(event);

		this.SetOpaque(this.opaqueCheckbox.checked);
		this.SetOnTop(this.onTopCheckbox.checked);

		this.ListTodaysLog();
	}

	PopOut() { //overrides
		const unPopButton = super.PopOut();

		this.opaqueBox.style.visibility = "hidden";
		this.onTopBox.style.visibility = "hidden";

		if (this.popOutWindow && !this.args.opaque){
			this.SetOpaque(true);
		}

		unPopButton.addEventListener("click", ()=> {
			this.opaqueBox.style.visibility = "visible";
			this.onTopBox.style.visibility = "visible";
			if (!this.args.opaque) {
				this.SetOpaque(false);
			}
		});
	}

	Log_onwheel(event) {
		if (this.hasEnded) return;
		if (event.deltaY > -1) return;

		if (this.list.scrollTop === 0) {
			this.ListNextLog();
		}
	}

	Log_onscroll(event) {
		if (this.hasEnded) return;

		if (this.list.scrollTop < 2) {
			this.list.scrollTop = 2;
			this.ListNextLog();
		}
	}

	async ListTodaysLog() {
		this.isLoading = true;

		try {
			const response = await fetch("log/list");
			if (response.status !== 200) LOADER.HttpErrorHandler(response.status);

			const text = await response.text();

			let split = text.split("\n");
			for (let i = 0; i < split.length - 1; i++) {
				if (split[i].length === 0) continue;
				this.Add(split[i]);
			}

			if (split.length > 1 && split[0].length >= 10) {
				let last = split[0].substring(0, 4) + split[0].substring(5, 7) + split[0].substring(8, 10);
				if (!isNaN(last)) {
					this.last = last;
				}
			}

			if (!this.last) {
				const now = new Date();
				this.last = `${now.getUTCFullYear()}${(now.getUTCMonth()+1).toString().padStart(2,"0")}${now.getUTCDate().toString().padStart(2,"0")}`;
			}

			this.list.scrollTop = 2;
		}
		catch (ex) {
			this.ConfirmBox(ex, true, "mono/error.svg");
		}
		finally {
			this.isLoading = false;
			await this.ListNextLog();

			if (this.args.autoScroll) {
				this.list.scrollTop = this.list.scrollHeight;
			}
		}
	}

	async ListNextLog() {
		if (this.hasEnded || this.isLoading) return;

		this.isLoading = true;

		try {
			const response = await fetch(`log/list?last=${this.last}`);
			if (response.status !== 200) LOADER.HttpErrorHandler(response.status);

			const text = await response.text();
			let split = text.split("\n");

			for (let i = split.length - 1; i >= 0; i--) {
				if (split[i].length === 0) continue;

				if (split[i] === "end") {
					this.hasEnded = true;
					const endElement = this.CreateLog("- END -");
					endElement.style.textAlign = "center";
					endElement.style.color = "#606060";
					endElement.style.paddingTop = endElement.style.paddingBottom = "16px";
					this.list.prepend(endElement);
					break;
				}

				const element = this.CreateLog(split[i]);
				this.list.prepend(element);
			}

			if (split.length > 1 && split[0].length >= 10) {
				let last = split[0].substring(0, 4) + split[0].substring(5, 7) + split[0].substring(8, 10);
				if (!isNaN(last)) {
					this.last = last;
				}
			}
		}
		catch (ex) {
			this.ConfirmBox(ex, true, "mono/error.svg");
		}
		finally {
			this.isLoading = false;
		}
	}

	LocalizeLog(log) {
		if (log.length < 19) return log;

		const head = log.substring(0, 19); //"yyyy-MM-dd HH:mm:ss" (UTC)
		if (head[4] !== "-" || head[7] !== "-" || head[10] !== " " || head[13] !== ":" || head[16] !== ":") {
			return log;
		}

		const utc = new Date(`${head.substring(0, 10)}T${head.substring(11, 19)}Z`);
		if (isNaN(utc.getTime())) return log;

		const local =
			`${utc.getFullYear()}-${(utc.getMonth()+1).toString().padStart(2,"0")}-${utc.getDate().toString().padStart(2,"0")} ` +
			`${utc.getHours().toString().padStart(2,"0")}:${utc.getMinutes().toString().padStart(2,"0")}:${utc.getSeconds().toString().padStart(2,"0")}`;

		return local + log.substring(19); //same 19-char width keeps columns aligned
	}

	CreateLog(log) {
		const element = document.createElement("div");
		element.textContent = this.LocalizeLog(log);
		element.style.fontFamily = "monospace";
		element.style.height = "24px";
		element.style.lineHeight = "24px";
		element.style.paddingLeft = "28px";
		element.style.whiteSpace = "pre-wrap";
		element.style.overflow = "hidden";

		if (log.length > 44) {
			element.style.backgroundSize = "20px 20px";
			element.style.backgroundPosition = "2px 50%";
			element.style.backgroundRepeat = "no-repeat";

			const category = log.substring(24, 44).trim();

			element.style.backgroundImage = {
				"AAA"           : "url(mono/rbac.svg)",
				"API"           : "url(mono/carabiner.svg)",
				"A.R.E.S."      : "url(mono/ares.svg)",
				"Integration"   : "url(mono/integration.svg)",
				"Backup"        : "url(mono/backup.svg)",
				"Certificate"   : "url(mono/certificate.svg)",
				"Database"      : "url(mono/database.svg)",
				"Vault"         : "url(mono/vault.svg)",
				"Debit-notes"   : "url(mono/notes.svg)",
				"Documentation" : "url(mono/documentation.svg)",
				"Infrastructure": "url(mono/infrastructure.svg)",
				"Fetch"         : "url(mono/ball.svg)",
				"ID-management" : "url(mono/lock.svg)",
				"Issues"        : "url(mono/issues.svg)",
				"Remote-access" : "url(mono/remote.svg)",
				"Reverse-proxy" : "url(mono/reverseproxy.svg)",
				"Watchdog"      : "url(mono/watchdog.svg)",
				"Scheduler"     : "url(mono/timeline.svg)",
			}[category] ?? "";
		}

		return element;
	}

	Add(log) {
		const element = this.CreateLog(log);
		this.list.appendChild(element);
		if (this.args.autoScroll) element.scrollIntoView();
	}

	SetOpaque(opaque) {
		if (opaque) {
			this.header.style.color = "";
			this.win.style.backgroundColor = "";
			this.win.style.backdropFilter = "";
			this.content.style.backgroundColor = "";
			this.listTitle.style.color = "var(--clr-light)";
			this.listTitle.style.background = "var(--grd-toolbar)";
			this.listTitle.style.boxShadow = "";
			this.list.style.color = "var(--clr-dark)";
			this.list.style.backgroundColor = "var(--clr-pane)";
			this.list.style.boxShadow = "";
		}
		else {
			this.header.style.transition = ".4s";
			this.win.style.transition = ".4s";
			this.listTitle.style.transition = ".4s";
			this.list.style.transition = ".4s";
			this.titleIcon.style.transition = ".4s";
			this.options.style.transition = ".4s";

			this.header.style.color = "var(--clr-contrast)";
			this.win.style.backgroundColor = "light-dark(rgba(184,184,184,.6), rgba(64,64,64,.7))";
			this.win.style.backdropFilter = "blur(2px)";
			this.content.style.backgroundColor = "transparent";
			this.listTitle.style.color = "var(--clr-contrast)";
			this.listTitle.style.background = "transparent";
			this.listTitle.style.boxShadow = "var(--clr-contrast) 0 0 1px 1px";
			this.list.style.color = "light-dark(var(--clr-dark), var(--clr-light))";
			this.list.style.backgroundColor = "transparent";
			this.list.style.boxShadow = "var(--clr-contrast) 0 0 1px 1px";
		}
	}

	SetOnTop(onTop) {
		if (onTop) {
			this.BringToFront = ()=> {
				super.BringToFront();
				this.win.style.zIndex = "9999999";
			};

			this.win.style.zIndex = "9999999";
		}
		else {
			this.BringToFront = ()=> {
				super.BringToFront();
			};
			this.win.style.zIndex = ++WIN.count;
		}
	}
}