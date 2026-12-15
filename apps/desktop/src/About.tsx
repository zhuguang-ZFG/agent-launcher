import { useRef, useState } from "react";
import license from "../../../LICENSE?raw";
import notice from "../../../NOTICE?raw";
import piLicense from "../../../vendor/pi/LICENSE?raw";
import "./about.css";

const documents = [
    { name: "LICENSE", text: license },
    { name: "NOTICE", text: notice },
    { name: "PI-LICENSE.txt", text: piLicense },
];

export default function About({ icon, version }: { icon: string; version?: string }) {
    const dialog = useRef<HTMLDialogElement>(null);
    const trigger = useRef<HTMLButtonElement>(null);
    const [selected, setSelected] = useState(0);

    return (
        <>
            <button className="brand" aria-label="关于 Embit" title="关于 Embit" aria-haspopup="dialog"
                ref={trigger} onClick={() => dialog.current?.showModal()}>
                <img id="brand-icon" src={icon} alt="" width="32" height="32" />
                <span><b>Embit</b></span>
            </button>
            <dialog className="about" aria-labelledby="about-title" ref={dialog}
                onClose={() => trigger.current?.focus()}
                onKeyDown={event => event.stopPropagation()}>
                <div className="dialog-header">
                    <h2 id="about-title">关于 Embit{version && <small>{version}</small>}</h2>
                    <button className="icon-button" aria-label="关闭关于 Embit" title="关闭" onClick={() => dialog.current?.close()}>×</button>
                </div>
                <fieldset className="about-files">
                    <legend>许可证与第三方声明</legend>
                    {documents.map(({ name }, index) => (
                        <label key={name}>
                            <input type="radio" name="notice" checked={index === selected} onChange={() => setSelected(index)} />
                            <span>{name}</span>
                        </label>
                    ))}
                </fieldset>
                {documents.map(({ name, text }, index) => (
                    <pre key={name} hidden={index !== selected} tabIndex={0} role="region" aria-label={name}>{text}</pre>
                ))}
            </dialog>
        </>
    );
}
