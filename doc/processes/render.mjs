// Renders the BPMN models to SVG and links their elements to code: node doc/processes/render.mjs
import { execFileSync } from 'node:child_process';
import { readFileSync, writeFileSync } from 'node:fs';
import { fileURLToPath } from 'node:url';

const saga = '../../src/EShop.Fulfillment/FulfillOrderSaga.cs';
const inventory = '../../src/EShop.Inventory/Reservations.cs';

const links = {
    fulfillment: {
        Submitted: `${saga}#L56`,
        Hold: 'stock-hold.svg',
        Cost: `${saga}#L112`,
        Approve: `${saga}#L117`,
        Expired: `${saga}#L158`,
        Decision: `${saga}#L127`,
        Confirm: `${saga}#L138`,
        Valid: `${saga}#L144`,
        Release: `${saga}#L168`,
        Support: `${saga}#L181`,
        Done: `${saga}#L197`,
        CancelStart: `${saga}#L187`
    },
    'stock-hold': {
        Requested: 'fulfillment.svg',
        Reserve: `${inventory}#L76`,
        ConfirmMsg: `${inventory}#L109`,
        ReleaseMsg: `${inventory}#L124`,
        Timer: `${inventory}#L136`,
        CancelHeld: `${inventory}#L147`,
        CancelConfirmed: `${inventory}#L147`,
        Shipped: `${inventory}#L150`,
        Free: `${inventory}#L173`
    }
};

const path = name => fileURLToPath(new URL(name, import.meta.url));

for (const [name, elements] of Object.entries(links)) {
    const svgPath = path(`${name}.svg`);
    execFileSync(
        'npx',
        ['--yes', 'bpmn-to-image@0.9.0', '--no-footer', '--no-title', `${path(`${name}.bpmn`)}:${svgPath}`],
        { stdio: 'inherit' });

    let svg = readFileSync(svgPath, 'utf8');
    for (const [id, href] of Object.entries(elements)) {
        const group = new RegExp(`<g class="djs-element[^"]*" data-element-id="${id}"`);
        if (!group.test(svg))
            throw new Error(`${name}: no element ${id}`);
        // The link wraps the element's parent group, which holds only that element.
        const start = svg.lastIndexOf('<g class="djs-group">', svg.search(group));
        let depth = 0;
        const tags = /<g\b[^>]*?(\/?)>|<\/g>/g;
        tags.lastIndex = start;
        for (let tag; (tag = tags.exec(svg));) {
            if (tag[0] === '</g>') depth--;
            else if (!tag[1]) depth++;
            if (depth === 0) {
                svg = `${svg.slice(0, start)}<a href="${href}">${svg.slice(start, tags.lastIndex)}</a>` +
                    svg.slice(tags.lastIndex);
                break;
            }
        }
    }
    // Keeps the diagram readable on dark backgrounds.
    svg = svg.replace(/(<svg\b[^>]*>)/, '$1<rect x="-9999" y="-9999" width="99999" height="99999" fill="white"/>');
    writeFileSync(svgPath, svg);
}
