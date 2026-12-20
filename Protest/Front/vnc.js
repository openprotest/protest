"use strict";

class Vnc extends Window {
	static loadPromise = null;
	static RFB = null;

	//the hypervisors whose APIs open their VMs' consoles, a VNC server for the gateway to log in to
	static CONSOLES = {
		proxmox: { name:"Proxmox", port:8006, username:"root@pam, or a token: user@pam!name", usernameTip:"An account of the Proxmox host, with its realm, or an API token with its secret for a password" },
		xen    : { name:"XCP-ng",  port:443,  username:"root", usernameTip:"An account of the pool master of XCP-ng or XenServer" }
	};

	constructor(args) {
		super();

		this.args = args ?? Object.create(null);

		Window.AddCssDependencies("vnc.css");

		this.rfb = null;

		const isRestored = this.args.autoconnect === false;
		delete this.args.autoconnect;
		if (isRestored) delete this.args.ares; //the user connects a restored window
		if (this.args.password === null) delete this.args.password;

		this.password = this.args.password ?? null;
		this.username = this.args.username || null; //a Mac account's, for macOS Screen Sharing

		const preload = document.createElement("link");
		preload.rel = "preload";
		preload.href = "mono/disconnect.svg";
		preload.as = "image";
		this.win.appendChild(preload);

		this.console = Vnc.CONSOLES[this.args.console] ?? null;
		this.SetTitle(this.console ? `${this.console.name} console` : "VNC");
		this.SetIcon(this.console ? "mono/hypervisor.svg" : "mono/vnc.svg");

		this.SetupToolbar();

		if (!this.args.isRecording) {
			this.connectButton    = this.AddToolbarButton("Connect", "mono/connect.svg?light");
			this.viewOnlyButton   = this.AddToolbarButton("View only", "mono/lock.svg?light");
			this.AddToolbarSeparator();
			this.cadButton        = this.AddToolbarButton("Send ctrl+alt+del", "mono/cad.svg?light");
			this.metaButton       = this.AddToolbarButton("Send meta", "mono/winkey.svg?light");
			this.sendTextButton   = this.AddToolbarButton("Send key-strokes", "mono/keyboard.svg?light");
			this.clipboardButton  = this.AddToolbarButton("Clipboard sync", "mono/clipboard.svg?light");
			this.AddToolbarSeparator();
			this.refreshButton    = this.AddToolbarButton("Refresh screen", "mono/update.svg?light");
		}

		this.screenDropDown   = this.AddToolbarDropdown("mono/monitor.svg?light");
		this.fitButton        = this.AddToolbarButton("Fit to window", "mono/fittoscreen.svg?light");
		this.fullScreenButton = this.AddToolbarButton("Full screen", "mono/fullscreen.svg?light");
		this.screenshotButton = this.AddToolbarButton("Save screenshot", "mono/download.svg?light");

		this.canvasBox = document.createElement("div");
		this.canvasBox.className = "vnc-canvas-box";
		this.content.appendChild(this.canvasBox);

		this.statusBox = document.createElement("div");
		this.statusBox.className = "vnc-status-box";
		this.statusBox.textContent = "Connecting...";

		if (!this.args.isRecording) {
			this.connectButton.onclick   = ()=> this.ConnectDialog(this.args.host);
			this.cadButton.onclick       = ()=> { if (this.rfb) this.rfb.sendCtrlAltDel(); };
			this.metaButton.onclick      = ()=> this.SendMeta();
			this.sendTextButton.onclick  = ()=> this.SendTextDialog();
			this.clipboardButton.onclick = ()=> this.ToggleClipboardSync();
			this.viewOnlyButton.onclick  = ()=> this.ToggleViewOnly();
			this.refreshButton.onclick   = ()=> this.RefreshScreen();
		}

		this.fitButton.onclick        = ()=> this.ToggleScaling();
		this.screenshotButton.onclick = ()=> this.SaveScreenshot();
		this.fullScreenButton.onclick = ()=> this.canvasBox.requestFullscreen();

		this.scaleViewport = true;
		this.viewOnly      = false;
		this.clipboardSync = false;

		this.screens     = [];
		this.screenIndex = Number.isInteger(this.args.screen) ? this.args.screen : null;

		this.screenDropDown.button.setAttribute("aria-label", "Select screen");
		this.UpdateScreenMenu();

		this.fitButton.style.borderBottom = "3px solid rgb(192,192,192)";

		if (!this.args.isRecording) {
			this._lastClipboard = null;
			this._clipboardSyncHandler = ()=> this.SyncClipboardToRemote();
			window.addEventListener("focus", this._clipboardSyncHandler);
			document.addEventListener("visibilitychange", this._clipboardSyncHandler);

			if (this.CanConnect() && !isRestored) {
				this.SetTitle(this.TitleText());
				this.Connect(this.args.host);
			}
			else {
				this.ConnectDialog(this.args.host ?? "", true);
			}
		}
	}

	async LoadNoVNC() {
		if (Vnc.RFB) return Vnc.RFB;

		Vnc.loadPromise ??= import("./novnc/core/rfb.js").then(
			module=> Vnc.RFB = module.default,
			ex=> {
				Vnc.loadPromise = null; //allow a retry on next attempt
				throw new Error(`Failed to load the noVNC library from ./novnc/ (${ex.message})`);
			}
		);

		return Vnc.loadPromise;
	}

	//a host, and a console's VM
	CanConnect() {
		return Boolean(this.args.host) && (!this.console || Boolean(this.args.vm));
	}

	TitleText() {
		return this.console ? `${this.console.name} - ${this.args.vmName || this.args.vm || this.args.host}` : `VNC - ${this.args.host}`;
	}

	async Connect() {
		if (!this.CanConnect()) return;
		const host = this.args.host;

		const target = this.console ? host : `${host}:${this.args.port || 5900}`; //a console's host can carry the API's port

		let RFB;
		try {
			RFB = await this.LoadNoVNC();
		}
		catch (ex) {
			this.ConfirmBox(ex.message, true, "mono/error.svg");
			return;
		}

		if (this.rfb) {
			try { this.rfb.disconnect(); } catch {}
			this.rfb = null;
		}

		this.connectButton.disabled = true;

		this.statusBox.style.display = "initial";
		this.statusBox.style.backgroundImage = "url(mono/connect.svg)";
		this.statusBox.textContent = "Connecting...";
		this.content.appendChild(this.statusBox);

		//vault credentials are resolved and authenticated by the server, only manual logins are handled by noVNC.
		//A username is only asked for by Macs, for Apple's authentication: noVNC asks for what is missing.
		//A console's VNC login is the server's, with the password the hypervisor gives it.
		const options = Object.create(null);
		if (!this.console && !this.args.credential && (this.password || this.username)) {
			options.credentials = {};
			if (this.username) options.credentials.username = this.username;
			if (this.password) options.credentials.password = this.password;
		}

		const fileParam = this.args.file ? `&file=${encodeURIComponent(this.args.file)}` : "";
		const credentialParam = this.args.credential ? `&credential=${encodeURIComponent(this.args.credential)}` : "";
		//the device attribute that holds its password, which the server reads and authenticates with
		const passwordAttributeParam = !this.args.credential && !this.password && this.args.file && this.args.passwordAttribute
			? `&passwordattribute=${encodeURIComponent(this.args.passwordAttribute)}` : "";
		const aresParam = this.args.ares ? `&ares=${encodeURIComponent(this.args.ares)}` : ""; //the A.R.E.S. call that opened this window
		//the VM, and the certificate the user approved for the hypervisor
		const consoleParam = this.console
			? `&console=${this.args.console}&vm=${encodeURIComponent(this.args.vm)}${this.args.thumbprint ? `&thumbprint=${this.args.thumbprint}` : ""}` : "";
		const url = `${KEEP.isSecure ? "wss" : "ws"}://${window.location.host}/ws/vnc?target=${encodeURIComponent(target)}${consoleParam}${fileParam}${credentialParam}${passwordAttributeParam}${aresParam}`;

		//a console's typed account goes first, for the server to log in to the hypervisor's API
		const login = this.console && !this.args.credential ? JSON.stringify({ username:this.args.username ?? "", password:this.password ?? "" }) : null;

		const NativeWebSocket = window.WebSocket;
		let sessionRecording = false;
		const win = this;
		//noVNC owns the socket; capture the gateway's text messages without passing them into the binary RFB stream:
		//its metadata, and A.R.E.S.'s requests for the screen.
		function CapturingWebSocket(address, protocols) {
			const socket = protocols === undefined ? new NativeWebSocket(address) : new NativeWebSocket(address, protocols);
			if (String(address) === url) {
				win.gatewaySocket = socket;
				if (login) socket.addEventListener("open", ()=> socket.send(login), { once:true });
				socket.addEventListener("message", event=> {
					if (typeof event.data !== "string") return;
					event.stopImmediatePropagation();
					try {
						const message = JSON.parse(event.data);
						if (message.sessionRecording === true) sessionRecording = true;
						if (message.ares === "screenshot") win.AnswerAresScreenshot(socket, message.id, message.outline === true);
						if (message.ares === "clipboard") win.AnswerAresClipboard(socket, message.id, message.text);
						if (message.ares === "control") win.SetAresControl(message.controlled === true);
					}
					catch {}
				});
			}
			return socket;
		}

		CapturingWebSocket.prototype = NativeWebSocket.prototype;
		Object.assign(CapturingWebSocket, { CONNECTING:0, OPEN:1, CLOSING:2, CLOSED:3 });

		try {
			window.WebSocket = CapturingWebSocket;
			this.rfb = new RFB(this.canvasBox, url, options);
		}
		catch (ex) {
			this.statusBox.textContent = ex.message;
			this.connectButton.disabled = false;
			return;
		}
		finally {
			window.WebSocket = NativeWebSocket;
		}

		this.HookScreens(this.rfb);

		this.rfb.scaleViewport = this.scaleViewport;
		this.rfb.clipViewport = false;
		this.rfb.background = "transparent";

		this.rfb.showDotCursor = true;

		this.rfb.viewOnly = this.viewOnly;

		this._securityFailed = false;

		//reconnecting replaces this.rfb before the old instance reports its disconnect, ignore events from stale instances
		const rfb = this.rfb;

		this.rfb.addEventListener("connect", ()=> {
			if (this.rfb !== rfb) return;
			if (this.args.ares) this.aresConnected = true;
			this.SetTitle(this.TitleText());
			this.statusBox.style.display = "none";
			this.connectButton.disabled = true;
			if (sessionRecording) this.ShowToast("This session is being recorded");
			if (this.viewOnly) Window.SendViewOnly(this.gatewaySocket, true);
		});

		this.rfb.addEventListener("disconnect", e=> {
			if (this.rfb !== rfb) return;
			this.rfb = null;
			this.connectButton.disabled = false;
			this.SetAresControl(false);

			if (this._securityFailed) return;

			this.statusBox.style.display = "initial";
			this.statusBox.style.backgroundImage = "url(mono/disconnect.svg)";
			this.statusBox.textContent = e.detail?.clean ? "Connection closed" : "Connection lost";
			this.content.appendChild(this.statusBox);
		});

		this.rfb.addEventListener("securityfailure", e=> {
			if (this.rfb !== rfb) return;
			this._securityFailed = true;
			this.statusBox.style.display = "initial";
			this.statusBox.style.backgroundImage = "url(mono/error.svg)";
			this.statusBox.textContent = this.console && e.detail?.reason ? e.detail.reason : "Security failure";
			this.connectButton.disabled = false;
			if (this.console) this.ConsoleDialog(false, e.detail?.reason);
			else this.PromptPasswordRetry(e.detail?.reason);
		});

		this.rfb.addEventListener("credentialsrequired", e=> {
			if (this.rfb !== rfb) return;
			this.ConnectDialog(this.args.host, false, true, e.detail?.types?.includes("username") === true);
		});

		this.rfb.addEventListener("clipboard", e=> {
			if (!this.clipboardSync) return;
			const text = e.detail?.text;
			if (!text) return;
			this._lastClipboard = text;
			navigator.clipboard?.writeText(text).catch(()=> {});
		});
	}

	ConnectDialog(target="", isNew=false, credentialsRequired=false, usernameRequired=false) {
		if (this.console) {
			this.ConsoleDialog(isNew);
			return;
		}

		const dialog = this.DialogBox("240px");
		if (dialog === null) return;

		const {okButton, cancelButton, innerBox, buttonBox} = dialog;
		okButton.value = "Connect";

		const dialogBox = innerBox.parentElement;
		dialogBox.style.maxWidth = "440px";
		dialogBox.parentElement.onclick = event=> event.stopPropagation();

		innerBox.style.display = "grid";
		innerBox.style.gridTemplateColumns = "100px minmax(50px, 250px)";
		innerBox.style.alignItems = "center";
		innerBox.style.margin = "20px 20px 0 20px";

		const methodLabel = document.createElement("div");
		methodLabel.style.gridArea = "1 / 1";
		methodLabel.textContent = "Method:";
		const methodBox = new FewBox(["Manual", "Credentials"]);
		methodBox.Select(0);
		methodBox.container.style.gridArea = "1 / 2";
		innerBox.append(methodLabel, methodBox.container);

		const hostLabel = document.createElement("div");
		hostLabel.style.gridArea = "3 / 1";
		hostLabel.textContent = "Host:";
		const hostInput = document.createElement("input");
		hostInput.style.gridArea = "3 / 2";
		hostInput.type = "text";
		hostInput.value = target ?? "";
		innerBox.append(hostLabel, hostInput);

		const portLabel = document.createElement("div");
		portLabel.style.gridArea = "4 / 1";
		portLabel.textContent = "Port:";
		const portInput = document.createElement("input");
		portInput.style.gridArea = "4 / 2";
		portInput.type = "number";
		portInput.min = "1";
		portInput.max = "65535";
		portInput.value = this.args.port || 5900;
		innerBox.append(portLabel, portInput);

		const usernameLabel = document.createElement("div");
		usernameLabel.style.gridArea = "5 / 1";
		usernameLabel.textContent = "Username:";
		const usernameInput = document.createElement("input");
		usernameInput.style.gridArea = "5 / 2";
		usernameInput.type = "text";
		usernameInput.placeholder = "optional";
		usernameInput.autocomplete = "off";
		usernameInput.value = this.username ?? "";
		innerBox.append(usernameLabel, usernameInput);

		const passwordLabel = document.createElement("div");
		passwordLabel.style.gridArea = "6 / 1";
		passwordLabel.textContent = "Password:";
		const passwordInput = document.createElement("input");
		passwordInput.style.gridArea = "6 / 2";
		passwordInput.type = "password";
		innerBox.append(passwordLabel, passwordInput);

		const rememberPasswordToggle = this.CreateRememberToggle(innerBox, passwordInput);
		rememberPasswordToggle.label.style.gridArea = "7 / 2 / 7 / 4";

		const credentialsLabel = document.createElement("div");
		credentialsLabel.style.gridArea = "5 / 1";
		credentialsLabel.textContent = "Credentials:";
		const credentialsInput = document.createElement("select");
		credentialsInput.style.gridArea = "5 / 2";
		innerBox.append(credentialsLabel, credentialsInput);

		dialogBox.style.transition = ".2s";

		const UpdateOkState = ()=> {
			const host = hostInput.value.trim().length > 0;
			okButton.disabled = !host || (methodBox.index === 1 && !credentialsInput.value);
		};

		const UpdateSelection = ()=> {
			const manual = methodBox.index === 0;

			innerBox.style.gridTemplateRows = manual ? "36px 8px repeat(5, 36px)" : "36px 8px repeat(3, 36px)";
			dialogBox.style.maxHeight = manual ? "316px" : "240px";

			usernameLabel.style.display    = manual ? "initial" : "none";
			usernameInput.style.display    = manual ? "initial" : "none";
			passwordLabel.style.display    = manual ? "initial" : "none";
			passwordInput.style.display    = manual ? "initial" : "none";

			credentialsLabel.style.display = manual ? "none" : "initial";
			credentialsInput.style.display = manual ? "none" : "initial";

			rememberPasswordToggle.label.style.opacity = manual ? 1 : 0;
			rememberPasswordToggle.label.style.display = manual ? "initial" : "none";

			UpdateOkState();
		};

		methodBox.container.onchange = UpdateSelection;

		const SelectVaultEntry = guid=> {
			methodBox.Select(1);
			credentialsInput.value = guid;
			UpdateOkState();
		};

		const listLoaded = Window.ListCredentials(credentialsInput).then(()=> {
			if (this.args.credential) {
				SelectVaultEntry(this.args.credential);
			}

			UpdateOkState();
		});

		this.AddDropTarget(dialogBox, {
			accept     : [Window.DRAG_CREDENTIALS],
			text       : "Drop credentials here...",
			labelParent: buttonBox,
			tip        : "Drop key to auto-fill",
			onDrop     : async (format, guid)=> {
				await listLoaded;
				SelectVaultEntry(guid);
			}
		});

		okButton.onclick = ()=> {
			const host = hostInput.value.trim();
			const port = parseInt(portInput.value) || 5900;
			const sameTarget = host === this.args.host && port === (this.args.port || 5900);
			this.args.host = host;
			this.args.port = port;

			if (methodBox.index === 0) {
				this.username = usernameInput.value.trim() || null;
				this.password = passwordInput.value.length > 0 ? passwordInput.value : null;

				//not a secret: it stays for the window, like its host
				if (this.username !== null) this.args.username = this.username;
				else delete this.args.username;

				if (rememberPasswordToggle.checkbox.checked && this.password !== null) {
					this.args.password = this.password;
				}
				else {
					delete this.args.password;
				}

				delete this.args.credential;
			}
			else {
				delete this.args.password;
				this.password = null;
				this.username = null; //the credential's own goes, on the server
				this.args.credential = credentialsInput.value;
			}

			//the device's saved password stays for its target, until a password or a credential is chosen
			if (!sameTarget || this.password !== null || this.args.credential) delete this.args.passwordAttribute;

			dialog.Close();

			if (credentialsRequired && sameTarget && this.rfb && !this.args.credential) {
				//empty rather than missing, or noVNC asks again
				this.rfb.sendCredentials({ username: this.username ?? "", password: this.password ?? "" });
			}
			else {
				//the logs put the connections of the A.R.E.S. call that opened this window on A.R.E.S., until the user connects it again
				if (this.aresConnected) delete this.args.ares;
				this.Connect();
			}
		};

		if (isNew) {
			this.CloseWithDialog(dialog);
		}
		else if (credentialsRequired) {
			cancelButton.onclick = ()=> {
				dialog.Close();
				try { this.rfb?.disconnect(); } catch {}
			};
		}

		hostInput.onkeydown = portInput.onkeydown = usernameInput.onkeydown = passwordInput.onkeydown = event=> {
			if (okButton.disabled) return;
			if (event.key === "Enter") okButton.click();
		};

		hostInput.onchange = hostInput.oninput = UpdateOkState;

		credentialsInput.onchange = UpdateOkState;

		UpdateSelection();

		//a server that asks for the login: what it lacks
		const focus = !credentialsRequired ? methodBox.container
			: usernameRequired && usernameInput.value.length === 0 ? usernameInput
			: passwordInput;
		setTimeout(()=> focus.focus(), 200);
	}

	//A VM's console: the hypervisor's API lists its VMs, with the account typed here or a vault credential. A certificate
	//this server doesn't trust is the user's to approve, by its fingerprint, which then goes with the connection.
	ConsoleDialog(isNew=false, reason=null) {
		const dialog = this.DialogBox("400px");
		if (dialog === null) return;

		const {okButton, innerBox, buttonBox, FitHeight} = dialog;
		okButton.value = "Connect";

		const dialogBox = innerBox.parentElement;
		const CreateRow = this.DialogRows(dialog);

		//why the listing failed, or else the last connection
		const message = document.createElement("div");
		message.style.gridColumn = "1 / 3";
		message.style.padding = "4px 0 8px 0";
		message.style.fontWeight = "600";
		message.style.overflowWrap = "anywhere";
		innerBox.appendChild(message);

		const methodBox = new FewBox(["Manual", "Credentials"]);
		methodBox.Select(this.args.credential ? 1 : 0);
		CreateRow("Method:", methodBox.container);

		const hostInput = document.createElement("input");
		hostInput.type = "text";
		hostInput.placeholder = `host, or host:${this.console.port}`;
		hostInput.value = this.args.host ?? "";
		CreateRow("Host:", hostInput);

		const usernameInput = document.createElement("input");
		usernameInput.type = "text";
		usernameInput.placeholder = this.console.username;
		usernameInput.autocomplete = "off";
		usernameInput.value = this.args.username ?? "";
		const usernameRow = CreateRow("Username:", usernameInput);
		usernameRow.label.title = this.console.usernameTip;

		const passwordInput = document.createElement("input");
		passwordInput.type = "password";
		const passwordRow = CreateRow("Password:", passwordInput);

		const rememberPasswordToggle = this.CreateRememberToggle(innerBox, passwordInput);
		rememberPasswordToggle.label.style.gridColumn = "2";
		if (!("password" in this.args) && this.password) passwordInput.value = this.password; //typed for this window, until it closes

		const credentialsInput = document.createElement("select");
		const credentialsRow = CreateRow("Credentials:", credentialsInput);

		const vmSelect = document.createElement("select");
		CreateRow("Virtual machine:", vmSelect);

		const certificateBox = document.createElement("div");
		certificateBox.style.whiteSpace = "pre-line";
		certificateBox.style.userSelect = "text";
		certificateBox.style.overflowWrap = "anywhere";
		certificateBox.style.padding = "8px 0";
		const certificateRow = CreateRow("Certificate:", certificateBox);
		certificateRow.label.style.alignSelf = "start";
		certificateRow.label.style.paddingTop = "8px";

		const trustToggle = this.CreateToggle("Trust this certificate", false, innerBox);
		trustToggle.label.style.gridColumn = "2";

		let thumbprint = this.args.thumbprint ?? null; //approved
		let offered = null; //presented, not trusted

		const ShowCertificate = certificate=> {
			offered = certificate?.fingerprint ?? null;
			certificateRow.Show(offered !== null);
			trustToggle.label.style.display = offered !== null ? "" : "none";
			trustToggle.checkbox.checked = false;
			if (offered === null) return;

			const problems = [];
			if (certificate.chainError) problems.push("is not from a trusted authority");
			if (certificate.nameMismatch) problems.push("does not name the host");
			const fingerprint = offered.match(/.{2}/g).join(":");
			certificateBox.textContent = `The host's certificate ${problems.length ? problems.join(" and ") : "is not trusted"}.\nSHA-256 fingerprint\n${fingerprint}`;
		};

		const ShowMessage = error=> {
			message.textContent = error ?? reason ?? "";
			message.style.display = message.textContent ? "" : "none";
		};

		const Login = ()=> methodBox.index === 0
			? { username:usernameInput.value.trim(), password:passwordInput.value }
			: { credential:credentialsInput.value };

		const HasLogin = ()=> hostInput.value.trim().length > 0
			&& (methodBox.index === 0 ? usernameInput.value.trim().length > 0 && passwordInput.value.length > 0 : credentialsInput.value.length > 0);

		const UpdateOkState = ()=> {
			okButton.disabled = !HasLogin() || !vmSelect.value;
		};

		const UpdateFields = ()=> {
			const manual = methodBox.index === 0;
			usernameRow.Show(manual);
			passwordRow.Show(manual);
			rememberPasswordToggle.label.style.display = manual ? "" : "none";
			credentialsRow.Show(!manual);
			FitHeight();
			UpdateOkState();
		};

		let listedKey = null;
		let listing = 0;
		const ListMachines = async ()=> {
			const host = hostInput.value.trim();
			const login = Login();
			const key = JSON.stringify([host, login, thumbprint]);
			if (key === listedKey) return;
			listedKey = key;

			const id = ++listing;
			vmSelect.textContent = "";
			vmSelect.disabled = true;
			ShowMessage(null);
			ShowCertificate(null);

			if (!HasLogin()) {
				vmSelect.append(new Option("Enter the host and the login", ""));
				UpdateFields();
				return;
			}

			vmSelect.append(new Option("Loading...", ""));
			UpdateFields();

			let result;
			try {
				const response = await fetch("vnc/vms", {
					method: "POST",
					body  : JSON.stringify({ platform:this.args.console, host:host, thumbprint:thumbprint, ...login }),
					signal: AbortSignal.timeout(30_000)
				});
				result = response.status === 200 ? await response.json() : { error:`The server answered ${response.status}` };
			}
			catch (ex) {
				result = { error:ex.message };
			}
			if (id !== listing) return;

			const machines = Array.isArray(result.machines) ? result.machines : [];
			vmSelect.textContent = "";
			for (const machine of machines) {
				const option = new Option(machine.state ? `${machine.name} (${machine.state})` : machine.name, machine.id);
				option.dataset.name = machine.name;
				vmSelect.append(option);
			}
			if (machines.length === 0) vmSelect.append(new Option(result.machines ? "No virtual machines" : "", ""));
			vmSelect.disabled = machines.length === 0;
			vmSelect.value = machines.find(machine=> machine.id === this.args.vm)?.id ?? machines[0]?.id ?? "";

			ShowCertificate(result.certificate);
			ShowMessage(result.error);
			UpdateFields();
		};

		const listLoaded = Window.ListCredentials(credentialsInput).then(()=> {
			if (this.args.credential) credentialsInput.value = this.args.credential;
		});

		this.AddDropTarget(dialogBox, {
			accept     : [Window.DRAG_CREDENTIALS],
			text       : "Drop credentials here...",
			labelParent: buttonBox,
			tip        : "Drop key to auto-fill",
			onDrop     : async (format, guid)=> {
				await listLoaded;
				methodBox.Select(1);
				credentialsInput.value = guid;
				UpdateFields();
				ListMachines();
			}
		});

		methodBox.container.onchange = ()=> {
			UpdateFields();
			ListMachines();
		};
		hostInput.onchange = usernameInput.onchange = passwordInput.onchange = credentialsInput.onchange = ListMachines;
		hostInput.oninput = usernameInput.oninput = passwordInput.oninput = UpdateOkState;
		vmSelect.onchange = UpdateOkState;

		trustToggle.checkbox.onchange = ()=> {
			if (!trustToggle.checkbox.checked || offered === null) return;
			thumbprint = offered;
			ListMachines();
		};

		okButton.onclick = ()=> {
			this.args.host = hostInput.value.trim();
			this.args.vm = vmSelect.value;

			const name = vmSelect.selectedOptions[0]?.dataset.name;
			if (name) this.args.vmName = name;
			else delete this.args.vmName;

			if (thumbprint) this.args.thumbprint = thumbprint;
			else delete this.args.thumbprint;

			if (methodBox.index === 0) {
				this.KeepTypedCredentials(usernameInput.value, passwordInput.value, rememberPasswordToggle.checkbox.checked);
			}
			else {
				this.password = null;
				delete this.args.password;
				this.args.credential = credentialsInput.value;
			}

			this.ConnectFromDialog(dialog);
		};

		if (isNew) this.CloseWithDialog(dialog);

		hostInput.onkeydown = usernameInput.onkeydown = passwordInput.onkeydown = event=> {
			if (event.key !== "Enter") return;
			if (!okButton.disabled) okButton.click();
			else ListMachines();
		};

		ShowMessage(null);
		ShowCertificate(null);
		UpdateFields();
		listLoaded.then(ListMachines);
		dialogBox.style.transition = "transform .2s, max-height .2s";

		setTimeout(()=> {
			const input = hostInput.value.trim().length === 0 ? hostInput
				: methodBox.index === 1 ? vmSelect
				: usernameInput.value.length === 0 ? usernameInput
				: passwordInput;
			input.focus();
		}, 200);
	}

	PromptPasswordRetry(reason) {
		const dialog = this.DialogBox("216px");
		if (dialog === null) return;

		const {okButton, cancelButton, innerBox} = dialog;
		okButton.value = "Retry";

		innerBox.style.padding = "20px";
		innerBox.parentElement.style.maxWidth = "400px";
		innerBox.parentElement.parentElement.onclick = event=> event.stopPropagation();

		const message = document.createElement("div");
		message.textContent = `Authentication failed${reason ? `: ${reason}` : ""}. Please try again.`;
		message.style.paddingBottom = "16px";
		message.style.fontWeight = "600";

		const CreateRow = (labelText, type, value)=> {
			const row = document.createElement("div");
			row.style.paddingBottom = "8px";

			const label = document.createElement("div");
			label.style.display = "inline-block";
			label.style.minWidth = "88px";
			label.textContent = labelText;

			const input = document.createElement("input");
			input.type = type;
			input.style.width = "calc(100% - 120px)";
			input.value = value;

			row.append(label, input);
			return input;
		};

		innerBox.append(message);

		const usernameInput = CreateRow("Username:", "text", this.args.credential ? "" : this.username ?? "");
		usernameInput.placeholder = "optional";
		usernameInput.autocomplete = "off";
		const passwordInput = CreateRow("Password:", "password", this.args.credential ? "" : this.password ?? "");
		innerBox.append(usernameInput.parentElement, passwordInput.parentElement);

		dialog.FitHeight(); //as tall as the message, which the reason can wrap, and the rows

		usernameInput.onkeydown = passwordInput.onkeydown = event=> {
			if (event.key === "Enter") okButton.click();
		};

		okButton.onclick = ()=> {
			this.username = usernameInput.value.trim() || null;
			this.password = passwordInput.value.length > 0 ? passwordInput.value : null;
			delete this.args.credential;

			if (this.username !== null) this.args.username = this.username;
			else delete this.args.username;

			//a remembered password follows the one typed here
			if ("password" in this.args) {
				if (this.password !== null) this.args.password = this.password;
				else delete this.args.password;
			}

			dialog.Close();
			this.Connect();
		};

		cancelButton.value = "Cancel";

		setTimeout(()=> {
			passwordInput.focus();
			passwordInput.select();
		}, 200);
	}

	SendTextDialog() {
		if (!this.rfb) return;

		const dialog = this.DialogBox("240px");
		if (dialog === null) return;

		const {okButton, innerBox} = dialog;
		okButton.value = "Send";

		innerBox.style.padding = "20px";
		innerBox.style.overflow = "hidden";
		innerBox.parentElement.style.maxWidth = "560px";
		innerBox.parentElement.parentElement.onclick = event=> event.stopPropagation();

		const textLabel = document.createElement("div");
		textLabel.textContent = "Text to send as keystrokes (Ctrl+Enter to send):";
		textLabel.style.paddingBottom = "8px";

		const textInput = document.createElement("textarea");
		textInput.style.width = "100%";
		textInput.style.height = "120px";
		textInput.style.boxSizing = "border-box";
		textInput.style.resize = "none";
		textInput.spellcheck = false;
		innerBox.append(textLabel, textInput);

		textInput.onkeydown = event=> {
			if (event.key === "Enter" && (event.ctrlKey || event.metaKey)) {
				event.preventDefault();
				okButton.click();
			}
		};

		okButton.onclick = ()=> {
			const text = textInput.value;
			dialog.Close();
			this.SendKeystrokes(text);
		};

		setTimeout(()=> textInput.focus(), 200);
	}

	SendMeta() {
		if (!this.rfb) return;
		this.rfb.sendKey(0xFFEB, "MetaLeft");
	}

	SendKeystrokes(text) {
		if (!this.rfb || !text) return;

		for (const ch of text) {
			let keysym;
			switch (ch) {
			case "\n":
			case "\r": keysym = 0xFF0D; break;
			case "\t": keysym = 0xFF09; break;
			default:
				const cp = ch.codePointAt(0);
				keysym = cp < 0x100 ? cp : 0x01000000 + cp;
				break;
			}

			this.rfb.sendKey(keysym, null);
		}
	}

	RefreshScreen() {
		if (!this.rfb || !Vnc.RFB) return;

		try {
			Vnc.RFB.messages.fbUpdateRequest(this.rfb._sock, false, 0, 0, this.rfb._fbWidth, this.rfb._fbHeight);
		}
		catch {}
	}

	//noVNC reads only the first screen of the layout and always shows the whole framebuffer, so the layout is
	//peeked before noVNC consumes it, and the selected screen is cropped with the display's clip viewport
	HookScreens(rfb) {
		this.screens = [];
		this.UpdateScreenMenu();

		const handleExtendedDesktopSize = rfb._handleExtendedDesktopSize.bind(rfb);
		rfb._handleExtendedDesktopSize = ()=> {
			const screens = Vnc.PeekScreenLayout(rfb._sock);
			const done = handleExtendedDesktopSize();
			if (done && screens && this.rfb === rfb) {
				this.screens = screens;
				this.UpdateScreenMenu();
				this.ApplyScreen();
			}
			return done;
		};

		const updateClip = rfb._updateClip.bind(rfb);
		rfb._updateClip = ()=> {
			const screen = this.SelectedScreen();
			if (!screen) {
				updateClip();
				return;
			}

			const display = rfb._display;
			const wasClipping = display.clipViewport;

			display.clipViewport = true;
			display.viewportChangeSize(screen.width, screen.height);
			const viewport = display._viewportLoc;
			display.viewportChangePos(screen.x - viewport.x, screen.y - viewport.y);

			//clipping can show or hide the scrollbars, as in noVNC
			if (!wasClipping) rfb._saveExpectedClientSize();
		};
	}

	//ExtendedDesktopSize: count, padding, then 16 bytes per screen (id, x, y, width, height, flags)
	static PeekScreenLayout(sock) {
		if (sock.rQwait("ExtendedDesktopSize", 4)) return null;
		const count = sock.rQpeek8();
		const length = 4 + count * 16;
		if (sock.rQwait("ExtendedDesktopSize", length)) return null;

		const bytes = sock.rQpeekBytes(length, false);
		const view = new DataView(bytes.buffer, bytes.byteOffset, bytes.byteLength);

		const screens = [];
		for (let i = 0; i < count; i++) {
			const offset = 4 + i * 16;
			screens.push({
				x     : view.getUint16(offset + 4),
				y     : view.getUint16(offset + 6),
				width : view.getUint16(offset + 8),
				height: view.getUint16(offset + 10)
			});
		}

		return screens.sort((a, b)=> a.x - b.x || a.y - b.y); //numbered left to right
	}

	SelectedScreen() {
		if (this.screenIndex === null) return null;
		return this.screens[this.screenIndex] ?? null;
	}

	//rebuilt whenever the server reports its layout, a single screen leaves nothing to choose
	UpdateScreenMenu() {
		const dropdown = this.screenDropDown;
		dropdown.list.textContent = "";
		dropdown.menu.style.height = `${(this.screens.length + 1) * 32 + 4}px`;
		dropdown.button.disabled = this.screens.length < 2;

		const selected = this.SelectedScreen();

		const AddOption = (text, index, isSelected)=> {
			const option = document.createElement("div");
			option.style.paddingLeft = "8px"; //no icons
			option.style.backgroundColor = isSelected ? "var(--clr-select)" : "";
			option.textContent = text;
			option.onclick = ()=> {
				dropdown.button.blur(); //closes the menu
				this.SelectScreen(index);
			};
			dropdown.list.append(option);
		};

		AddOption("All screens", null, selected === null);
		for (let i = 0; i < this.screens.length; i++) {
			const screen = this.screens[i];
			AddOption(`Screen ${i + 1} (${screen.width} x ${screen.height})`, i, screen === selected);
		}
	}

	//null shows all screens, the choice is kept in the args so a restored window keeps it
	SelectScreen(index) {
		this.screenIndex = index;
		if (index === null) delete this.args.screen;
		else this.args.screen = index;

		this.UpdateScreenMenu();
		this.ApplyScreen();
	}

	ApplyScreen() {
		if (!this.rfb) return;
		this.rfb._updateClip();
		this.rfb._updateScale();
	}

	ToggleScaling() {
		this.scaleViewport = !this.scaleViewport;
		this.fitButton.style.borderBottom = this.scaleViewport ? "3px solid rgb(192,192,192)" : "none";
		if (this.rfb) this.rfb.scaleViewport = this.scaleViewport;
	}

	ToggleViewOnly() {
		this.viewOnly = !this.viewOnly;

		this.cadButton.disabled = this.viewOnly;
		this.metaButton.disabled = this.viewOnly;
		this.sendTextButton.disabled = this.viewOnly;

		if (this.rfb) this.rfb.viewOnly = this.viewOnly;
		this.viewOnlyButton.style.borderBottom = this.viewOnly ? "3px solid rgb(192,192,192)" : "none";

		//before the handshake is through, the gateway would read text as RFB
		if (this.rfb?._rfbConnectionState === "connected") Window.SendViewOnly(this.gatewaySocket, this.viewOnly);
	}

	ToggleClipboardSync() {
		this.clipboardSync = !this.clipboardSync;
		this.clipboardButton.style.borderBottom = this.clipboardSync ? "3px solid rgb(192,192,192)" : "none";
	}

	async SyncClipboardToRemote() {
		if (!this.rfb || this.viewOnly) return;
		if (!this.clipboardSync) return;
		if (WIN.focused !== this) return;
		if (!document.hasFocus()) return;
		if (!navigator.clipboard?.readText) return;

		let text;
		try {
			text = await navigator.clipboard.readText();
		}
		catch {
			return;
		}

		if (text && text !== this._lastClipboard) {
			this._lastClipboard = text;
			this.rfb.clipboardPasteFrom(text);
		}
	}

	//What the window is connected to, for the user to attach it to an A.R.E.S. message: the tool that works in it, its protocol and its host.
	//Null while it is not connected. A recording is not a connection.
	AresConnection() {
		if (this.rfb?._rfbConnectionState !== "connected" || this.args.isRecording) return null;
		return {tool:"remote_desktop", kind:"vnc", target:this.console ? `${this.args.host}, VM ${this.args.vmName || this.args.vm}` : this.args.host};
	}

	//the selected screen, as it is shown, like a saved screenshot
	AnswerAresScreenshot(socket, id, outline) {
		const backbuffer = this.rfb?._display?._backbuffer;
		const screen = this.SelectedScreen() ?? (backbuffer ? {x:0, y:0, width:backbuffer.width, height:backbuffer.height} : null);
		this.AnswerScreenshot(socket, id, this.rfb?._rfbConnectionState === "connected" ? backbuffer : null, screen, screen, outline);
	}

	//as a paste from the local clipboard puts it
	AnswerAresClipboard(socket, id, text) {
		if (this.rfb?._rfbConnectionState !== "connected") {
			Window.AnswerClipboard(socket, id, "The session is not connected.");
			return;
		}

		this.rfb.clipboardPasteFrom(String(text ?? ""));
		Window.AnswerClipboard(socket, id);
	}

	SaveScreenshot() {
		if (!this.rfb) return;

		const Save = blob=> {
			if (!blob) return;

			const url = URL.createObjectURL(blob);
			const link = document.createElement("a");
			link.href = url;

			const host = this.args.host ?? "vnc";
			const stamp = new Date().toISOString().replace(/[:.]/g, "-").slice(0, 19);
			link.download = `${host}_${stamp}.png`;

			document.body.appendChild(link);
			link.click();
			link.remove();

			setTimeout(()=> URL.revokeObjectURL(url), 1000);
		};

		//only the selected screen, as it is shown
		const screen = this.SelectedScreen();
		if (screen) {
			const canvas = document.createElement("canvas");
			canvas.width = screen.width;
			canvas.height = screen.height;
			canvas.getContext("2d").drawImage(this.rfb._display._backbuffer, screen.x, screen.y, screen.width, screen.height, 0, 0, screen.width, screen.height);
			canvas.toBlob(Save);
		}
		else {
			this.rfb.toBlob(Save);
		}
	}

	Close() { //overrides
		window.removeEventListener("focus", this._clipboardSyncHandler);
		document.removeEventListener("visibilitychange", this._clipboardSyncHandler);

		if (this.rfb) {
			try { this.rfb.disconnect(); } catch {}
			this.rfb = null;
		}
		super.Close();
	}
}

class VncRecording extends Vnc {
	static SPEED_STEPS = [.5, 1, 2, 4, 8, 16];

	constructor(args) {
		super({ ...(args ?? {}), isRecording: true });

		Window.AddCssDependencies("recordingplayback.css");

		this.canvasBox.style.bottom = "72px";

		this.meta = null;
		this.durationMs = 0;
		this.currentMs = 0;
		this.playing = true;
		this.speed = 1;
		this.ended = false;

		this.controlSocket = null;

		this.SetTitle("VNC recording");
		this.SetIcon("mono/playback.svg");

		this.AddToolbarSeparator();
		this.AddSendToChatButton();

		this.timelineBox = document.createElement("div");
		this.timelineBox.className = "vr-timeline";
		this.content.appendChild(this.timelineBox);

		this.timeLabel = document.createElement("div");
		this.timeLabel.className = "vr-time";
		this.timeLabel.textContent = "00:00 / 00:00";
		this.timelineBox.appendChild(this.timeLabel);

		this.speedLabel = document.createElement("div");
		this.speedLabel.className = "vr-speed-label";
		this.timelineBox.appendChild(this.speedLabel);

		this.track = document.createElement("div");
		this.track.className = "vr-track";
		this.timelineBox.appendChild(this.track);

		this.progress = document.createElement("div");
		this.progress.className = "vr-progress";
		this.progress.style.backgroundColor = "#606060";
		this.track.appendChild(this.progress);

		this.playhead = document.createElement("div");
		this.playhead.className = "vr-playhead";
		this.track.appendChild(this.playhead);

		const controlsRow = document.createElement("div");
		controlsRow.className = "vr-controls";
		this.timelineBox.appendChild(controlsRow);

		this.playPauseButton = document.createElement("button");
		this.playPauseButton.className = "vr-button";
		this.playPauseButton.style.backgroundImage = "url(mono/pause.svg)";
		this.playPauseButton.style.left = "8px";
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
			const response = await fetch(`/recordings/meta?protocol=vnc&id=${encodeURIComponent(this.args.recordingId)}`);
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

		this.SetTitle(`VNC recording - ${meta.host} (${new Date(meta.start).toLocaleString()})`);

		try {
			this.RFB = await this.LoadNoVNC();
		}
		catch (ex) {
			this.statusBox.textContent = ex.message;
			return;
		}

		this.ConnectPlayback(0);
	}

	ConnectPlayback(startMs) {
		this.TeardownPlayback();

		this.currentMs = startMs;
		this.ended = false;

		this.statusBox.style.display = "initial";
		this.statusBox.style.backgroundImage = "url(mono/connect.svg)";
		this.statusBox.textContent = "Loading recording...";
		this.content.appendChild(this.statusBox);

		const wsUrl = `${KEEP.isSecure ? "wss" : "ws"}://${window.location.host}/ws/recordingplayback?protocol=vnc&id=${encodeURIComponent(this.args.recordingId)}&t=${Math.round(startMs)}`;
		const controlSocket = new WebSocket(wsUrl);
		controlSocket.binaryType = "arraybuffer";
		this.controlSocket = controlSocket;

		const fakeChannel = {
			binaryType: "arraybuffer",
			protocol: "",
			readyState: WebSocket.CONNECTING,
			onopen: ()=>{},
			onmessage: ()=>{},
			onerror: ()=>{},
			onclose: ()=>{},
			send: ()=>{},
			close: ()=> { try { controlSocket.close(); } catch {} }
		};

		let rfb;
		try {
			rfb = new this.RFB(this.canvasBox, fakeChannel, {});
		}
		catch (ex) {
			this.statusBox.textContent = ex.message;
			return;
		}
		this.rfb = rfb;

		this.HookScreens(rfb);

		rfb.viewOnly = true;
		rfb.scaleViewport = this.scaleViewport;
		rfb.background = "transparent";
		rfb.showDotCursor = false;

		rfb.addEventListener("connect", ()=> {
			if (this.rfb !== rfb) return;
			this.statusBox.style.display = "none";
		});

		rfb.addEventListener("disconnect", ()=> {
			if (this.rfb !== rfb) return;

			this.playing = false;
			this.ended = true;
			this.playPauseButton.style.backgroundImage = "url(mono/play.svg)";

			this.currentMs = this.durationMs;
			this.UpdateClockDisplay();
		});

		rfb.addEventListener("credentialsrequired", ()=> {
			if (this.rfb !== rfb) return;
			try { rfb.sendCredentials({ username: "", password: "" }); } catch {} //a recorded Mac asks for a username too
		});

		controlSocket.onopen = ()=> {
			fakeChannel.readyState = WebSocket.OPEN;
			fakeChannel.onopen();

			if (!this.playing) {
				controlSocket.send(JSON.stringify({ cmd: "pause" }));
			}
		};

		controlSocket.onclose = e=> {
			fakeChannel.readyState = WebSocket.CLOSED;
			fakeChannel.onclose(e);
		};

		controlSocket.onerror = e=> fakeChannel.onerror(e);
		controlSocket.onmessage = e=> fakeChannel.onmessage({ data: e.data });
	}

	TeardownPlayback() {
		if (this.controlSocket) {
			try { this.controlSocket.close(); } catch {}
			this.controlSocket = null;
		}

		this.rfb = null;

		this.canvasBox.textContent = "";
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
		const steps = VncRecording.SPEED_STEPS;
		const index = steps.indexOf(this.speed);
		const nextIndex = Math.min(steps.length - 1, Math.max(0, index + direction));
		if (nextIndex === index) return;

		this.speed = steps[nextIndex];
		this.SendControl({ cmd: "speed", x: this.speed });
		this.UpdateSpeedDisplay();
	}

	UpdateSpeedDisplay() {
		const steps = VncRecording.SPEED_STEPS;
		this.speedLabel.textContent = this.speed === 1 ? "" : `${this.speed}x`;
		this.rewindButton.disabled = this.speed <= steps[0];
		this.fastForwardButton.disabled = this.speed >= steps[steps.length - 1];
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

	Close() { //overrides
		clearInterval(this._tickHandle);
		this.TeardownPlayback();
		super.Close();
	}
}
