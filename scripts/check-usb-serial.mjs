import { resolve } from 'node:path';
import { fileURLToPath } from 'node:url';
import { scanUsb } from '../apps/cli/src/backends/usb-serial.mjs';
export { classifyPorts, parseConnected } from '../apps/cli/src/backends/usb-serial.mjs';

if (process.argv[1] && resolve(process.argv[1]) === fileURLToPath(import.meta.url)) {
    console.log(JSON.stringify(scanUsb(), null, 2));
}
