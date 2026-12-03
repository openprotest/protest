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
		const dialog = this.DialogBox("390px");
		if (dialog === null) return;

		const {okButton, innerBox} = dialog;
		innerBox.style.padding = "20px";
		innerBox.parentElement.style.maxWidth = "400px";
		dialog.okButton.value = "Connect";

		const CreateSelect = (labelText, values, currentValue)=> {
			const container = document.createElement("div");
			container.style.padding = "4px";

			const label = document.createElement("div");
			label.style.display = "inline-block";
			label.style.minWidth = "100px";
			label.textContent = `${labelText}:`;

			const select = document.createElement("select");
			select.style.width = "calc(100% - 116px)";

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

			container.append(label, select);
			innerBox.append(container);
			return select;
		};

		const connectionType = CreateSelect(
			"Connection",
			[
				{value:"browser", text:"Web API (browser)"},
				{value:"server",  text:"COM port (server)"}
			],
			this.connectionType
		);

		if (!("serial" in navigator)) {
			connectionType.querySelector('option[value="browser"]').disabled = true;
			if (connectionType.value === "browser") connectionType.value = "server";
		}

		const comPort = CreateSelect("Port", [], null);
		comPort.disabled = connectionType.value === "browser";

		const UpdateOkState = ()=> {
			okButton.disabled = connectionType.value === "server" && !comPort.value;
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

		connectionType.onchange = ()=> {
			if (connectionType.value === "server") {
				comPort.disabled = false;
				RefreshPorts();
			}
			else {
				comPort.disabled = true;
				comPort.selectedIndex = -1;
				UpdateOkState();
			}
		};

		comPort.onchange = UpdateOkState;

		if (connectionType.value === "server") RefreshPorts();

		okButton.onclick = async ()=> {
			const settings = {
				baudRate: Number.parseInt(baudRate.value),
				dataBits: Number.parseInt(dataBits.value),
				stopBits: Number.parseInt(stopBits.value),
				parity: parity.value,
				flowControl: flowControl.value,
				port: comPort.value
			};

			this.connectionType = connectionType.value;
			this.serial = settings;
			this.args.connectionType = this.connectionType;
			this.args.serial = {...settings};
			dialog.Close();
			await this.Connect();
		};

		setTimeout(()=> connectionType.focus(), 200);
	}

	async Connect() {
		if (this.connectionType === "server") {
			this.ConnectViaServer();
		}
		else {
			await this.ConnectViaBrowser();
		}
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
			this.ws.send(JSON.stringify(attach ? {attach} : this.serial));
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
				this.AttachSession(this.ws, {tool:"serial_session", target:attach ? null : this.serial.port});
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
		if (this.connectionType === "server") {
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
