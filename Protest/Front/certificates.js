"use strict";
class Certificates extends List {
	static DOWNLOAD_FORMATS = [
		{name:"PEM", format:"certificate", suffix:".crt", info:"The certificate as text, without the private key."},
		{name:"DER", format:"certificate", suffix:".cer", info:"The certificate in binary form, without the private key.", isBinary:true},
		{name:"Chain", format:"chain", suffix:"-chain.pem", info:"The certificate followed by its issuers, as text."},
		{name:"P7B", format:"pkcs7", suffix:".p7b", info:"The certificate and its issuers, in a PKCS #7 container."},
		{name:"Public", format:"publickey", suffix:".pub", info:"Only the public key, as text."},
		{name:"Private", format:"privatekey", suffix:".key", info:"Only the private key, as PKCS #8 text. (NOT ENCRYPTED)", encrypted:{format:"encryptedkey", suffix:"-encrypted.key", info:"Only the private key, as PKCS #8 text, encrypted with the password of the certificate."}},
		{name:"Legacy", format:"legacykey", suffix:".key", info:"Only the private key, in the traditional RSA or EC form. (NOT ENCRYPTED)"},
		{name:"Bundle", format:"bundle", suffix:".pem", info:"The private key, the certificate, and its issuers in one text file. (NOT ENCRYPTED)"}
	];

	constructor(args) {
		super(args);

		Window.AddCssDependencies("certificates.css");
		Window.AddCssDependencies("list.css");

		this.SetTitle("Certificates");
		this.SetIcon("mono/certificate.svg");

		const columns = [
			"name",
			{label:"status", render:entry=> this.StyleStatusLabel(document.createElement("div"), entry.status?.v)},
			{label:"issued at", value:entry=> this.FormatValidityDate(entry["issued at"]?.v)},
			{label:"expired at", value:entry=> this.FormatValidityDate(entry["expired at"]?.v)}
		];

		if (this.args.sort === "date" || this.args.sort === "size") this.args.sort = "";
		this.SetupColumns(columns);
		this.columnsOptions.style.display = "none";
		this.listBox.onDoubleClick = (entry, element)=> this.OpenInfo(element.id);

		this.SetupToolbar();
		this.createButton = this.AddToolbarButton("Create certificate", "mono/add.svg?light");
		this.deleteButton = this.AddToolbarButton("Delete", "mono/delete.svg?light");
		this.AddToolbarSeparator();
		this.uploadButton = this.AddToolbarButton("Upload", "mono/upload.svg?light");
		this.downloadButton = this.AddToolbarButton("Download", "mono/download.svg?light");

		this.createButton.onclick   = () => this.CreateDialog();
		this.deleteButton.onclick   = () => this.Delete();
		this.uploadButton.onclick   = () => this.UploadDialog();
		this.downloadButton.onclick = () => this.Download();

		this.UpdateAuthorization();

		this.GetCertFiles();
	}

	UpdateAuthorization() { //overrides
		this.canWrite = KEEP.authorization.includes("*") || KEEP.authorization.includes("certificates:write");
		this.createButton.disabled = !this.canWrite;
		this.deleteButton.disabled = !this.canWrite;
		this.uploadButton.disabled = !this.canWrite;
		this.downloadButton.disabled = !this.canWrite;
		super.UpdateAuthorization();
	}

	async GetCertFiles() {
		try {
			const response = await fetch("config/cert/list");
			if (response.status !== 200) LOADER.HttpErrorHandler(response.status);

			const json = await response.json();
			if (json.error) throw(json.error);

			this.link = json;
			this.RefreshList();
		}
		catch (ex) {
			this.ConfirmBox(ex, true, "mono/error.svg");
		}
	}

	RefreshList() { //overrides
		if (this.link?.data) {
			const now = Date.now();
			for (const entry of Object.values(this.link.data)) {
				const status = this.GetValidityStatus(entry["issued at"]?.v, entry["expired at"]?.v, now);
				if (status) {
					entry.status = {v:status};
				}
				else {
					delete entry.status;
				}
			}
		}
		super.RefreshList();
	}

	FormatValidityDate(value) {
		const timestamp = Date.parse(value);
		return Number.isFinite(timestamp) ? new Date(timestamp).toLocaleDateString(UI.regionalFormat) : "--";
	}

	GetValidityStatus(issuedAt, expiresAt, now = Date.now()) {
		const start = Date.parse(issuedAt);
		const end = Date.parse(expiresAt);
		if (!Number.isFinite(start) || !Number.isFinite(end) || start > end) return null;

		if (now < start) return "Not yet valid";
		if (now > end) return "Expired";
		if (end < now + 14 * 24 * 60 * 60 * 1000) return "Expires soon";
		return "Valid";
	}

	StyleStatusLabel(label, status) {
		label.replaceChildren();
		label.style.fontWeight = "bold";
		label.style.display = "inline-flex";
		label.style.alignItems = "center";
		label.style.gap = "4px";

		const statusIcon = document.createElement("span");
		statusIcon.style.display = "inline-block";
		statusIcon.style.flex = "0 0 20px";
		statusIcon.style.width = "20px";
		statusIcon.style.height = "20px";
		statusIcon.style.maskSize = "contain";
		statusIcon.style.maskRepeat = "no-repeat";
		statusIcon.style.maskPosition = "center";
		label.appendChild(statusIcon);

		const statusText = document.createElement("span");
		statusText.textContent = status ?? "--";
		label.appendChild(statusText);

		switch (status) {
		case "Not yet valid":
			label.style.color = "oklch(from rgb(0,162,232) calc(l / 1.4) c h)";
			statusIcon.style.maskImage = "url(mono/indeterminate.svg)";
			break;

		case "Expires soon":
			label.style.color = "oklch(from var(--clr-warning) calc(l / 1.6) c h)";
			statusIcon.style.maskImage = "url(mono/warning.svg)";
			break;

		case "Valid":
			label.style.color = `oklch(from ${UI.PingColor(0)} calc(l / 1.8) c h)`;
			statusIcon.style.maskImage = "url(mono/checked.svg)";
			break;

		case "Expired":
			label.style.color = "oklch(from var(--clr-critical) calc(l / 1.2) c h)";
			statusIcon.style.maskImage = "url(mono/critical.svg)";
			break;
		}

		statusIcon.style.backgroundColor = label.style.color;

		return label;
	}

	async OpenInfo(name) {
		try {
			this.ShowInfo(await this.GetInfo(name, ""));
		}
		catch (ex) {
			if (ex instanceof Error) {
				this.ConfirmBox(ex, true, "mono/error.svg");
			}
			else {
				this.PasswordDialog(name);
			}
		}
	}

	PasswordDialog(name) {
		const dialog = this.DialogBox("120px");
		if (dialog === null) return;

		const {okButton, innerBox} = dialog;
		const dialogBox = innerBox.parentElement;
		dialogBox.style.maxWidth = "400px";
		dialogBox.style.transition = ".2s";
		innerBox.style.textAlign = "center";

		const passwordLabel = document.createElement("div");
		passwordLabel.textContent = "Password:";
		passwordLabel.style.display = "inline-block";
		passwordLabel.style.height = "32px";
		passwordLabel.style.lineHeight = "32px";
		passwordLabel.style.paddingRight = "8px";

		const passwordInput = document.createElement("input");
		passwordInput.type = "password";
		passwordInput.style.marginTop = "20px";
		passwordInput.style.width = "min(calc(100% - 8px), 200px)";

		const errorLabel = document.createElement("div");
		errorLabel.className = "certificates-error";
		errorLabel.style.marginTop = "8px";

		innerBox.append(passwordLabel, passwordInput, errorLabel);

		passwordInput.focus();

		let isBusy = false;
		okButton.onclick = async ()=> {
			if (isBusy) return;
			isBusy = true;

			try {
				const json = await this.GetInfo(name, passwordInput.value);
				if (!innerBox.isConnected) return;

				dialog.Close();
				setTimeout(()=> this.ShowInfo(json), WIN.ANIME_DURATION);
			}
			catch (ex) {
				errorLabel.textContent = ex;
				dialogBox.style.maxHeight = `${dialogBox.offsetHeight + innerBox.scrollHeight - innerBox.clientHeight}px`;
				passwordInput.select();
				isBusy = false;
			}
		};

		passwordInput.onkeydown = event=> {
			if (event.key === "Enter") {
				okButton.click();
			}
		};
	}

	async GetInfo(name, password) {
		const entry = this.link?.data[name];
		const response = await fetch(`config/cert/info?name=${encodeURIComponent(name)}`, {
			method: "POST",
			body: JSON.stringify({password: password})
		});

		if (response.status !== 200) LOADER.HttpErrorHandler(response.status);

		const json = await response.json();
		if (json.error) throw(json.error);

		const status = this.GetValidityStatus(json.issuedAt, json.expiresAt);
		if (json.validitySaved && status && entry && this.link?.data[name] === entry) {
			entry["issued at"] = {v:new Date(json.issuedAt).toISOString()};
			entry["expired at"] = {v:new Date(json.expiresAt).toISOString()};
			this.RefreshList();
		}

		return json;
	}

	ShowInfo(json) {
		const status = this.GetValidityStatus(json.issuedAt, json.expiresAt);

		const dialog = this.DialogBox("80%");
		if (dialog === null) return;

		const {okButton, cancelButton, innerBox} = dialog;
		okButton.value = "Close";
		cancelButton.style.display = "none";

		innerBox.style.padding = "20px 20px 0 20px";
		innerBox.style.userSelect = "text";
		innerBox.parentElement.style.top = "10%";
		innerBox.parentElement.style.maxWidth = "800px";

		const CreateLine = (name, value)=> {
			const container = document.createElement("div");
			container.style.padding = "4px 0";
			innerBox.appendChild(container);

			const nameLabel = document.createElement("div");
			nameLabel.textContent = `${name}:`;
			nameLabel.style.display = "inline-block";
			nameLabel.style.width = "max(100px, 35%)";
			nameLabel.style.overflow = "hidden";
			nameLabel.style.textOverflow = "ellipsis";
			nameLabel.style.whiteSpace = "nowrap";

			const valueLabel = document.createElement("div");
			valueLabel.textContent = value;
			valueLabel.style.display = "inline-block";
			valueLabel.style.fontWeight = "bold";
			valueLabel.style.width = "calc(100% - max(100px, 35%))";
			valueLabel.style.overflow = "hidden";
			valueLabel.style.textOverflow = "ellipsis";

			container.append(nameLabel, valueLabel);
			return valueLabel;
		};

		CreateLine("Subject", json.subject);
		this.StyleStatusLabel(CreateLine("Status", ""), status);
		CreateLine("Issuer", json.issuer);
		CreateLine("Friendly name", json.friendlyName);
		CreateLine("Thumbprint", json.thumbprint);
		CreateLine("Serial number", json.serialNumber);

		CreateLine("Issued at", json.issuedAt);
		CreateLine("Expires at", json.expiresAt);

		CreateLine("Has private key", json.hasPrivateKey);

		CreateLine("Signature algorithm", json.signatureAlgorithm);
		CreateLine("Public key algorithm", json.publicKeyAlgorithm);

		CreateLine("Version", json.version);
		CreateLine("Key size", json.keySize);

		CreateLine("DNS Names", json.dnsNames);

		setTimeout(()=>{ okButton.focus(); }, WIN.ANIME_DURATION);
	}

	CreateDialog() {
		const dialog = this.DialogBox("420px");
		if (dialog === null) return;

		const {okButton, innerBox} = dialog;

		okButton.value = "Create";

		innerBox.parentElement.style.maxWidth = "640px";

		innerBox.style.padding = "16px 32px";
		innerBox.style.display = "grid";
		innerBox.style.gridTemplateColumns = "auto 150px auto auto";
		innerBox.style.gridTemplateRows = "repeat(6, 38px) 72px";
		innerBox.style.alignItems = "center";

		let counter = 0;
		const AddParameter = (name, tag, type, properties) => {
			counter++;

			const label = document.createElement("div");
			label.style.gridArea = `${counter} / 2`;
			label.textContent = `${name}:`;

			const input = document.createElement(tag);
			input.style.gridArea = `${counter} / 3`;
			if (type) {
				input.type = type;
			}

			for (let param in properties) {
				input[param] = properties[param];
			}

			innerBox.append(label, input);

			return input;
		};

		const nameInput = AddParameter("Name", "input", "text");

		const domainInput = AddParameter("Domain", "input", "text");

		const rsaKeyInput = AddParameter("RSA key size", "select", null);
		for (let i=0; i<5; i++) {
			const option = document.createElement("option");
			option.value = 256 * 2 ** i;
			option.text = `${option.value} bits`;
			rsaKeyInput.appendChild(option);
		}
		rsaKeyInput.value = 2048;

		const hashAlgorithmInput = AddParameter("Hash algorithm", "select", null);
		for (const algorithm of ["MD5", "SHA1", "SHA-256", "SHA-384", "SHA-512", "SHA3-256", "SHA3-384", "SHA3-512"]) {
			const option = document.createElement("option");
			option.value = algorithm.toLowerCase();
			option.text = algorithm;
			hashAlgorithmInput.appendChild(option);
		}
		hashAlgorithmInput.value = "sha-256";

		const now = new Date();
		const validAfter = AddParameter("Valid after", "input", "date", {value: now.toISOString().substring(0, 10)});

		const after5y = new Date(now.setFullYear(now.getFullYear() + 5));
		const validBefore = AddParameter("Valid before", "input", "date", {value: after5y.toISOString().substring(0, 10)});

		const subjectAlternativeInput = AddParameter("Alternative names", "textarea", null, {placeholder: "comma separated list"});
		subjectAlternativeInput.style.resize = "none";

		const passwordInput = AddParameter("Password", "input", "password");

		setTimeout(()=>nameInput.focus(), 200);

		okButton.onclick = async ()=> {
			let requiredFieldMissing = false;
			let requiredFields = [nameInput, domainInput];

			for (let i=0; i<requiredFields.length; i++) {
				if (requiredFields[i].value.length === 0) {
					if (!requiredFieldMissing) requiredFields[i].focus();
					requiredFields[i].required = true;
					requiredFieldMissing = true;
					requiredFields[i].style.animationDuration = `${(i+1)*.1}s`;
				}
				else {
					requiredFields[i].required = false;
				}
			}

			if (requiredFieldMissing) return;

			let body = `name=${nameInput.value}\n`;
			body += `domain=${domainInput.value}\n`;
			body += `keysize=${rsaKeyInput.value}\n`;
			body += `hash=${hashAlgorithmInput.value}\n`;
			body += `validafter=${validAfter.value}\n`;
			body += `validbefore=${validBefore.value}\n`;
			body += `alternative=${subjectAlternativeInput.value}\n`;
			body += `password=${passwordInput.value}\n`;

			try {
				const response = await fetch("config/cert/create", {
					method: "POST",
					body: body
				});

				if (response.status !== 200) LOADER.HttpErrorHandler(response.status);

				const json = await response.json();
				if (json.error) throw (json.error);

				this.link = json;
				this.RefreshList();
			}
			catch (ex) {
				this.ConfirmBox(ex, true, "mono/error.svg");
			}

			dialog.Close();
		};
	}

	Delete() {
		if (this.args.select === null) return;

		this.ConfirmBox("Are you sure you want delete this certificate?").addEventListener("click", async()=> {
			try {
				const response = await fetch(`config/cert/delete?name=${encodeURIComponent(this.args.select)}`, { method: "POST" });
				if (response.status !== 200) LOADER.HttpErrorHandler(response.status);

				const json = await response.json();
				if (json.error) throw(json.error);

				this.selected = null;
				this.args.select = null;

				this.link = json;
				this.RefreshList();
			}
			catch (ex) {
				this.ConfirmBox(ex, true, "mono/error.svg");
			}
		});
	}

	UploadDialog() {
		const dialog = this.DialogBox("200px");
		if (dialog === null) return;

		const {okButton, cancelButton, innerBox} = dialog;
		okButton.value = "Upload";
		okButton.disabled = true;
		innerBox.className = "certificates-upload";

		const message = document.createElement("div");
		message.className = "certificates-upload-message";
		message.textContent = "Drop a certificate file here to upload it";
		message.setAttribute("aria-live", "polite");

		const passwordLabel = document.createElement("label");
		passwordLabel.textContent = "Certificate password (optional)";
		passwordLabel.style.display = "none";

		const passwordInput = document.createElement("input");
		passwordInput.type = "password";
		passwordInput.autocomplete = "off";
		passwordLabel.appendChild(passwordInput);

		let file = null;
		let isBusy = false;

		this.AddDropTarget(innerBox.parentElement, {
			accept: [Window.DRAG_FILES],
			text  : "Drop a certificate here to upload...",
			onDrop: (format, data, event)=> {
				if (isBusy) return;

				file = null;
				passwordInput.value = "";
				passwordLabel.style.display = "none";
				okButton.disabled = true;

				if (event.dataTransfer.files.length !== 1) {
					message.textContent = "Please drop a single file.";
					return;
				}

				const droppedFile = event.dataTransfer.files[0];
				if (!droppedFile.name.toLowerCase().endsWith(".pfx")) {
					message.textContent = "Unsupported file type.";
					return;
				}

				file = droppedFile;
				message.textContent = file.name;
				passwordLabel.style.display = "block";
				okButton.disabled = false;
				passwordInput.focus();
			}
		});

		passwordInput.onkeydown = event=> {
			if (event.key === "Enter") okButton.click();
		};

		okButton.onclick = async ()=> {
			if (!file || isBusy) return;

			const formData = new FormData();
			formData.append("file", file);
			if (passwordInput.value) {
				formData.append("password", passwordInput.value);
			}

			isBusy = true;
			okButton.disabled = cancelButton.disabled = passwordInput.disabled = true;
			message.textContent = "Uploading certificate...";

			try {
				const response = await fetch("config/cert/upload", {
					method: "POST",
					body: formData
				});

				if (response.status !== 200) LOADER.HttpErrorHandler(response.status);

				const json = await response.json();
				if (json.error) throw (json.error);

				this.link = json;
				this.RefreshList();
				passwordInput.value = "";
				dialog.Close();
			}
			catch (ex) {
				message.textContent = ex;
				isBusy = false;
				okButton.disabled = cancelButton.disabled = passwordInput.disabled = false;
			}
		};

		innerBox.append(message, passwordLabel);
	}

	Download() {
		if (!this.args.select) return;

		const dialog = this.DialogBox("260px");
		if (dialog === null) return;

		const {okButton, innerBox} = dialog;
		const dialogBox = innerBox.parentElement;

		const name = this.args.select;
		const baseName = name.replace(/\.[^.]+$/, "");
		const extension = name.slice(baseName.length);

		const formats = [
			{name:extension.slice(1).toUpperCase() || "Original", suffix:extension, info:"The original file, unchanged.", isOriginal:true},
			...Certificates.DOWNLOAD_FORMATS
		];

		const cache = {};
		let isUnlocked = false;
		let isExpanded = false;
		let isAsking = false; //download was clicked, and it needs the password
		let isBusy = false;
		let previewTimeout = null;

		okButton.value = "Download";

		dialogBox.style.left = "16px";
		dialogBox.style.right = "16px";
		dialogBox.style.maxWidth = "720px";
		dialogBox.style.transition = ".2s";
		innerBox.className = "certificates-download";

		const formatBox = new FewBox(formats.map(o=> o.name));
		formatBox.container.setAttribute("role", "group");
		formatBox.container.setAttribute("aria-label", "Format");
		formatBox.select.setAttribute("aria-label", "Format");

		const fileLabel = document.createElement("div");
		fileLabel.className = "certificates-file";

		const infoLabel = document.createElement("div");
		infoLabel.className = "certificates-info";
		infoLabel.setAttribute("aria-live", "polite");

		const encryptBox = document.createElement("div");
		encryptBox.className = "certificates-info";
		const encryptToggle = this.CreateToggle("Encrypt with the certificate password", false, encryptBox);

		const previewHeader = document.createElement("div");
		previewHeader.tabIndex = 0;
		previewHeader.className = "certificates-preview-header";
		previewHeader.textContent = "Preview";
		previewHeader.setAttribute("role", "button");

		const passwordLabel = document.createElement("label");
		passwordLabel.className = "certificates-password";
		passwordLabel.textContent = "Password:";

		const passwordInput = document.createElement("input");
		passwordInput.type = "password";
		passwordInput.autocomplete = "off";
		passwordLabel.appendChild(passwordInput);

		const errorLabel = document.createElement("div");
		errorLabel.className = "certificates-error";
		errorLabel.setAttribute("aria-live", "polite");

		const previewBox = document.createElement("div");
		previewBox.className = "certificates-preview";

		const previewInput = document.createElement("textarea");
		previewInput.readOnly = true;
		previewInput.spellcheck = false;
		previewInput.setAttribute("aria-label", "Preview");

		const copyButton = document.createElement("button");
		copyButton.type = "button";
		copyButton.className = "certificates-copy";

		previewBox.append(previewInput, copyButton);
		innerBox.append(formatBox.container, fileLabel, infoLabel, encryptBox, previewHeader, passwordLabel, errorLabel, previewBox);

		let copyTimeout = null;
		const ResetCopyButton = ()=> {
			clearTimeout(copyTimeout);
			copyButton.textContent = "Copy";
			copyButton.style.backgroundImage = "";
		};

		const GetEntry = ()=> {
			const entry = formats[formatBox.index];
			return entry.encrypted && encryptToggle.checkbox.checked ? entry.encrypted : entry;
		};

		const CanPreview = entry=> !entry.isOriginal && !entry.isBinary;

		const UpdateForm = ()=> {
			const entry = GetEntry();
			const canPreview = CanPreview(entry);
			const needsPassword = !isUnlocked && (isAsking || (canPreview && isExpanded));
			const showPreview = isUnlocked && canPreview && isExpanded;

			if (!isUnlocked && !needsPassword) passwordInput.value = "";

			fileLabel.textContent = baseName + entry.suffix;
			infoLabel.textContent = entry.info;
			errorLabel.textContent = "";
			previewInput.value = showPreview ? cache[entry.format] ?? "" : "";

			encryptBox.style.display = formats[formatBox.index].encrypted && (!isUnlocked || passwordInput.value) ? "" : "none";
			previewHeader.style.display = canPreview ? "" : "none";
			previewHeader.setAttribute("aria-expanded", String(isExpanded));
			passwordLabel.style.display = needsPassword ? "" : "none";
			previewBox.style.display = showPreview ? "" : "none";
			previewInput.setSelectionRange(0, 0); //otherwise it scrolls to the end when it gets the focus
			previewInput.scrollTop = 0;
			copyButton.style.display = previewInput.value ? "" : "none";
			ResetCopyButton();
			dialogBox.style.maxHeight = showPreview ? "680px" : "260px";
		};

		const ShowError = text=> {
			errorLabel.textContent = text;
			if (previewBox.style.display === "none") { //an open preview already has room for it
				dialogBox.style.maxHeight = "320px";
			}
		};


		const RequestPem = async (format, password)=> {
			const response = await fetch(`config/cert/export?name=${encodeURIComponent(name)}`, {
				method: "POST",
				body: JSON.stringify({password: password, format: format})
			});

			if (response.status !== 200) LOADER.HttpErrorHandler(response.status);

			const json = await response.json();
			if (json.error) throw(json.error);

			cache[format] = json.pem;
			isUnlocked = true;
		};

		const GetPem = async entry=> {
			errorLabel.textContent = "";

			try {
				if (!cache[entry.format]) await RequestPem(entry.format, passwordInput.value);
			}
			catch (ex) {
				if (entry === GetEntry()) {
					ShowError(ex);
					passwordInput.select();
				}
			}

			return cache[entry.format];
		};

		const LoadPreview = async ()=> {
			const entry = GetEntry();
			if (!isExpanded || !CanPreview(entry)) return;

			if (await GetPem(entry) && entry === GetEntry()) {
				UpdateForm();
			}
		};

		//waits a little, so moving through the formats with the arrow keys does not request each one
		const OnFormatChange = ()=> {
			UpdateForm();
			clearTimeout(previewTimeout);
			previewTimeout = setTimeout(async ()=> {
				await probe;
				if (isUnlocked) LoadPreview();
			}, 200);
		};

		const SaveFile = (filename, url)=> {
			const link = document.createElement("a");
			link.download = filename;
			link.href = url;
			link.click();
		};

		formatBox.Select(0);
		formatBox.container.onchange = ()=> {
			isAsking = false;
			OnFormatChange();
		};
		encryptToggle.checkbox.onchange = OnFormatChange;
		UpdateForm();
		formatBox.container.focus();

		//a certificate that opens with an empty password never asks for one
		const probe = RequestPem("certificate", "").then(()=> {
			passwordInput.value = "";
			encryptToggle.checkbox.checked = false;
			UpdateForm();
		}).catch(()=> {});

		previewHeader.onclick = async ()=> {
			isExpanded = !isExpanded;
			isAsking = false;
			UpdateForm();

			await probe;
			if (isUnlocked) {
				LoadPreview();
			}
			else if (isExpanded) {
				passwordInput.select();
			}
		};

		previewHeader.onkeydown = event=> {
			if (event.key === "Enter" || event.key === " ") {
				event.preventDefault();
				previewHeader.onclick();
			}
		};

		passwordInput.onkeydown = async event=> {
			if (event.key !== "Enter" || !passwordInput.value) return;

			if (isAsking) {
				okButton.click();
				return;
			}

			await LoadPreview();
			if (isUnlocked) previewInput.focus();
		};

		copyButton.onclick = async ()=> {
			ResetCopyButton();
			errorLabel.textContent = "";

			try {
				await Ares.CopyText(previewInput.value, previewInput.ownerDocument);
				copyButton.textContent = "Copied";
				copyButton.style.backgroundImage = "url(mono/checked.svg)";
				copyTimeout = setTimeout(ResetCopyButton, 2000);
			}
			catch {
				ShowError("Unable to copy");
			}
		};

		const Save = async entry=> {
			if (entry.isOriginal) {
				SaveFile(name, `config/cert/download?name=${encodeURIComponent(name)}`);
				return true;
			}

			await probe;
			if (!isUnlocked && !passwordInput.value) {
				isAsking = true;
				UpdateForm();
				passwordInput.select();
				return false;
			}

			const pem = await GetPem(entry);
			if (!pem || !innerBox.isConnected) return false;

			const content = entry.isBinary
				? Uint8Array.from(atob(pem.replace(/-----[^-]+-----|\s/g, "")), c=> c.charCodeAt(0))
				: pem;

			const url = URL.createObjectURL(new Blob([content], {type: "application/octet-stream"}));
			SaveFile(baseName + entry.suffix, url);
			setTimeout(()=> URL.revokeObjectURL(url), 1000);
			return true;
		};

		okButton.onclick = async ()=> {
			if (isBusy) return;
			isBusy = true;

			//once saved it stays busy, the button can still be clicked while the dialog fades out
			if (await Save(GetEntry())) dialog.Close();
			else isBusy = false;
		};
	}

	InflateElement(element, entry) { //overrides
		super.InflateElement(element, entry);
		element.style.backgroundImage = "url(mono/certificate.svg)";
	}
}
