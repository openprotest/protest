"use strict";
class Rs232 extends PtyHost {

	constructor(args) {
		super(args);

		this.SetTitle("RS-232 Console");
		this.SetIcon("mono/serialconsole.svg");

		this.port = null;
		this.reader = null;
		this.writer = null;

		this.reading = false;
		this.disconnecting = false;

		this.connectionType = args?.connectionType ?? (("serial" in navigator) ? "browser" : "server");

		this.serial = {
			baudRate: 9600,
			dataBits: 8,
			stopBits: 1,
			parity: "none",
			flowControl: "none",
			port: ""
		};

		if (args && args.serial) {
			Object.assign(this.serial, args.serial);
		}

		//a port of a console server, through the network
		this.tcp = {
			host: "",
			port: "",
			mode: "raw"
		};

		if (args && args.tcp) {
			Object.assign(this.tcp, args.tcp);
		}

		this.ws = null;

		//an A.R.E.S. session to take over, once: reconnecting asks for the settings
		const attach = this.args.attach;
		delete this.args.attach;

		if (attach) {
			this.connectionType = "server";
			this.ConnectViaServer(attach);
		}
		else {
			this.ConnectDialog();
		}
	}

	Close() { //overrides
		this.Disconnect();
		super.Close();
	}

	ConnectDialog() { //overrides
		const dialog = this.DialogBox("465px");
		if (dialog === null) return;

		const {okButton, innerBox} = dialog;
		innerBox.style.padding = "20px";
		innerBox.parentElement.style.maxWidth = "400px";
		dialog.okButton.value = "Connect";

		const CreateRow = (labelText, input)=> {
			const container = document.createElement("div");
			container.style.padding = "4px";

			const label = document.createElement("div");
			label.style.display = "inline-block";
			label.style.minWidth = "100px";
			label.textContent = `${labelText}:`;

			input.style.width = "calc(100% - 116px)";

			container.append(label, input);
			innerBox.append(container);
			return input;
		};

		const CreateSelect = (labelText, values, currentValue)=> {
			const select = document.createElement("select");

			for (const value of values) {
				const option = document.createElement("option");

				if (typeof value === "object") {
					option.value = value.value;
					option.textContent = value.text;
				}
				else {
					option.value = value;
					option.textContent = value;
				}

				if (String(option.value) === String(currentValue)) {
					option.selected = true;
				}

				select.appendChild(option);
			}

			return CreateRow(labelText, select);
		};

		const CreateInput = (labelText, type, value, placeholder)=> {
			const input = document.createElement("input");
			input.type = type;
			input.value = value ?? "";
			input.placeholder = placeholder;
			return CreateRow(labelText, input);
		};

		const connectionType = CreateSelect(
			"Connection",
			[
				{value:"browser", text:"Web API (browser)"},
				{value:"server",  text:"COM port (server)"},
				{value:"tcp",     text:"Network (TCP)"}
			],
			this.connectionType
		);

		if (!("serial" in navigator)) {
			connectionType.querySelector('option[value="browser"]').disabled = true;
			if (connectionType.value === "browser") connectionType.value = "server";
		}

		const comPort = CreateSelect("Port", [], null);

		const host = CreateInput("Host", "text", this.tcp.host, "Console server");
		const tcpPort = CreateInput("TCP port", "number", this.tcp.port, "e.g. 4001");
		tcpPort.min = 1;
		tcpPort.max = 65535;

		const mode = CreateSelect(
			"Protocol",
			[
				{value:"raw",     text:"Raw TCP"},
				{value:"rfc2217", text:"Telnet (RFC 2217)"}
			],
			this.tcp.mode
		);

		const baudRate = CreateSelect(
			"Baud rate",
			["300", "600", "1200", "2400", "4800", "9600", "19200", "38400", "57600", "115200"],
			this.serial.baudRate
		);

		const dataBits = CreateSelect(
			"Data bits",
			["7", "8"],
			this.serial.dataBits
		);

		const stopBits = CreateSelect(
			"Stop bits",
			["1", "2"],
			this.serial.stopBits
		);

		const parity = CreateSelect(
			"Parity",
			[
				{value:"none", text:"None"},
				{value:"even", text:"Even"},
				{value:"odd",  text:"Odd"}
			],
			this.serial.parity
		);

		const flowControl = CreateSelect(
			"Flow control",
			[
				{value:"none",     text:"None"},
				{value:"hardware", text:"Hardware (RTS/CTS)"}
			],
			this.serial.flowControl
		);

		const UpdateOkState = ()=> {
			const port = Number(tcpPort.value);
			okButton.disabled =
				connectionType.value === "server" && !comPort.value ||
				connectionType.value === "tcp" && (host.value.trim().length === 0 || !Number.isInteger(port) || port < 1 || port > 65535);
		};

		//the dialog is as tall as the rows it shows, plus its buttons, and grows or shrinks as they change. Hidden, it keeps its height
		const dialogBox = innerBox.parentElement;
		const FitHeight = ()=> {
			const buttons = innerBox.style.bottom;
			innerBox.style.bottom = "auto";
			const rows = innerBox.offsetHeight;
			innerBox.style.bottom = buttons;

			if (rows > 0) dialogBox.style.maxHeight = `${rows + Number.parseInt(buttons)}px`;
		};

		//the network's fields only for TCP, and the port's settings are the console server's own over raw TCP
		const UpdateFields = ()=> {
			const isTcp = connectionType.value === "tcp";
			comPort.parentElement.style.display = isTcp ? "none" : "";
			comPort.disabled = connectionType.value !== "server";

			for (const input of [host, tcpPort, mode]) {
				input.parentElement.style.display = isTcp ? "" : "none";
			}

			const serverSettings = isTcp && mode.value === "raw";
			for (const select of [baudRate, dataBits, stopBits, parity, flowControl]) {
				select.disabled = serverSettings;
				select.title = serverSettings ? "Set on the console server" : "";
			}

			FitHeight();
			UpdateOkState();
		};

		const RefreshPorts = async ()=> {
			comPort.textContent = "";

			let ports = [];
			try {
				const response = await fetch("serial/ports");
				ports = await response.json();
			}
			catch {}

			if (ports.length === 0) {
				const option = document.createElement("option");
				option.value = "";
				option.textContent = "No ports found";
				comPort.appendChild(option);
			}
			else {
				for (const p of ports) {
					const option = document.createElement("option");
					option.value = p;
					option.textContent = p;
					if (p === this.serial.port) option.selected = true;
					comPort.appendChild(option);
				}
			}

			UpdateOkState();
		};

		connectionType.onchange = ()=> {
			if (connectionType.value === "server") {
				RefreshPorts();
			}
			else if (connectionType.value === "browser") {
				comPort.selectedIndex = -1;
			}
			UpdateFields();
		};

		mode.onchange = UpdateFields;
		comPort.onchange = UpdateOkState;
		host.oninput = tcpPort.oninput = UpdateOkState;

		host.onkeydown = tcpPort.onkeydown = event=> {
			if (event.key === "Enter" && !okButton.disabled) okButton.click();
		};

		if (connectionType.value === "server") RefreshPorts();
		UpdateFields();
		dialogBox.style.transition = "transform .2s, max-height .2s"; //from its first height on, it grows and shrinks smoothly

		okButton.onclick = async ()=> {
			const settings = {
				baudRate: Number.parseInt(baudRate.value),
				dataBits: Number.parseInt(dataBits.value),
				stopBits: Number.parseInt(stopBits.value),
				parity: parity.value,
				flowControl: flowControl.value,
				port: connectionType.value === "server" ? comPort.value : this.serial.port
			};

			this.connectionType = connectionType.value;
			this.serial = settings;
			this.args.connectionType = this.connectionType;
			this.args.serial = {...settings};

			if (this.connectionType === "tcp") {
				this.tcp = {host:host.value.trim(), port:Number.parseInt(tcpPort.value), mode:mode.value};
				this.args.tcp = {...this.tcp};
			}

			dialog.Close();
			await this.Connect();
		};

		setTimeout(()=> (connectionType.value === "tcp" && host.value.length === 0 ? host : connectionType).focus(), 200);
	}

	async Connect() {
		if (this.connectionType === "browser") {
			await this.ConnectViaBrowser();
		}
		else {
			this.ConnectViaServer();
		}
	}

	//What the server opens: a port of its own, or a console server's through the network
	Handshake() {
		if (this.connectionType !== "tcp") return this.serial;

		const {baudRate, dataBits, stopBits, parity, flowControl} = this.serial;
		return {baudRate, dataBits, stopBits, parity, flowControl, host:this.tcp.host, tcpPort:this.tcp.port, mode:this.tcp.mode};
	}

	//The connection's target, for A.R.E.S.: the port, or the console server's host and port
	Target() {
		if (this.connectionType !== "tcp") return this.serial.port;

		const host = this.tcp.host.includes(":") ? `[${this.tcp.host}]` : this.tcp.host;
		return `${host}:${this.tcp.port}`;
	}

	ConnectViaServer(attach = null) {
		this.statusBox.style.display = "initial";
		this.statusBox.style.backgroundImage = "url(mono/connect.svg)";
		this.statusBox.textContent = "Connecting...";
		this.content.appendChild(this.statusBox);

		if (this.ws !== null) {
			try {
				this.ws.close();
			}
			catch {}
		}

		try {
			this.ws = new WebSocket(`${KEEP.isSecure ? "wss" : "ws"}://${window.location.host}/ws/serial`);
		}
		catch {}

		this.ws.onopen = ()=> {
			this.ws.send(JSON.stringify(attach ? {attach} : this.Handshake()));
		};

		this.ws.onclose = ()=> {
			this.statusBox.style.display = "initial";
			this.statusBox.style.backgroundImage = "url(mono/disconnect.svg)";
			this.statusBox.textContent = "Connection closed";
			this.content.appendChild(this.statusBox);
		};

		this.ws.onmessage = e=> {
			let json = JSON.parse(e.data);
			if (json.connected) {
				this.statusBox.style.display = "none";
				this.AttachSession(this.ws, {tool:"serial_session", target:attach ? null : this.Target()});
				this.content.focus();
				if (json.sessionRecording === true) this.ShowToast("This session is being recorded");
			}
			else if (json.error) {
				setTimeout(()=> { this.ConfirmBox(json.error, true, "mono/error.svg"); }, 200);
			}
		};
	}

	async ConnectViaBrowser() {
		if (!("serial" in navigator)) {
			this.ConfirmBox("Web Serial API is not supported by this browser.", true, "mono/warning.svg");
			return;
		}

		if (this.port) {
			await this.DisconnectBrowser();
		}

		try {
			const port = await navigator.serial.requestPort();
			this.port = port;

			this.statusBox.textContent = "Opening serial port...";

			await this.port.open({
				baudRate: this.serial.baudRate,
				dataBits: this.serial.dataBits,
				stopBits: this.serial.stopBits,
				parity: this.serial.parity,
				flowControl: this.serial.flowControl
			});

			this.ws = {
				readyState: 1,
				send: data=> {this.Send(data);},
				close: ()=> {this.Disconnect();}
			};

			this.statusBox.textContent = `Connected (${this.serial.baudRate}, ${this.serial.dataBits}${this.serial.parity[0].toUpperCase()}${this.serial.stopBits})`;
			this.reading = true;

			this.ReadLoop();
		}
		catch (error) {
			this.ConfirmBox(`Failed to open serial port: ${error}`, true, "mono/error.svg");

			this.ws = null;
			this.reader = null;
			this.writer = null;

			if (this.port) {
				try {
					await this.port.close();
				}
				catch {}
			}

			this.port = null;
			this.statusBox.textContent = "Disconnected";
		}
	}

	async ReadLoop() {
		if (!this.port || !this.port.readable) return;
		const decoder = new TextDecoder("utf-8");

		try {
			this.reader = this.port.readable.getReader();
			while (this.reading) {
				const {value, done} = await this.reader.read();
				if (done) break;
				if (!value || value.length === 0) continue;

				const text = decoder.decode(value, {stream:true});

				if (text.length > 0) {
					this.HandleMessage(text);
				}
			}

			const remaining = decoder.decode();
			if (remaining.length > 0) {
				this.HandleMessage(remaining);
			}
		}
		catch (error) {
			if (this.reading) {
				console.error("Serial read error:", error);
				this.statusBox.textContent = "Serial read error";
			}
		}
		finally {
			if (this.reader) {
				try {
					this.reader.releaseLock();
				}
				catch {}
				this.reader = null;
			}

			if (this.reading) {
				this.reading = false;
				this.SetDisconnectedState();
			}
		}
	}

	async Send(data) {
		if (!this.port || !this.port.writable) return;
		if (data === null || data === undefined) return;
		if (data.length === 0) return;

		try {
			if (!this.writer) {
				this.writer = this.port.writable.getWriter();
			}

			const encoder = new TextEncoder();
			const bytes = encoder.encode(data);
			await this.writer.write(bytes);
		}
		catch (error) {
			console.error("Serial write error:", error);
			this.statusBox.textContent = "Serial write error";
		}
	}

	async Disconnect() {
		if (this.connectionType !== "browser") {
			if (this.ws !== null) {
				try {
					this.ws.close();
				}
				catch {}
				this.ws = null;
			}
			this.SetDisconnectedState();
			return;
		}

		await this.DisconnectBrowser();
	}

	async DisconnectBrowser() {
		if (this.disconnecting) return;

		this.disconnecting = true;
		this.reading = false;

		try {
			if (this.reader) {
				try {
					await this.reader.cancel();
				}
				catch {}
			}

			if (this.reader) {
				try {
					this.reader.releaseLock();
				}
				catch {}
				this.reader = null;
			}

			if (this.writer) {
				try {
					this.writer.releaseLock();
				}
				catch {}

				this.writer = null;
			}

			if (this.port) {
				try {
					await this.port.close();
				}
				catch (error) {
					console.warn("Serial port close error:", error);
				}
			}
		}
		finally {
			this.port = null;
			this.reader = null;
			this.writer = null;
			this.ws = null;
			this.SetDisconnectedState();
			this.disconnecting = false;
		}
	}

	SetDisconnectedState() {
		this.statusBox.textContent = "Disconnected";
	}
}
