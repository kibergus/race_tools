"""
Utility to render and interactively align rFactor track boundaries on top of
Google Maps satellite imagery.

Instructions for devising track corrections:
1. Run this script: `python3 utils/render_rfactor_track.py <track_name>`.
   The script will automatically:
   - Find the matching .AIW file in `track_extractor/unpacked/`.
   - Re-run `parse_aiw.py` to regenerate the GeoJSON with your updated corrections.
   - Generate an interactive HTML tuning page and open it directly in your browser.
2. In the browser:
   - Drag or use sliders / arrow keys / Q/E to align track boundaries with satellite tarmac.
   - Click "Copy Correction" to copy the exact `track_data.Correction(...)` snippet.
   - Update the track's entry in `race_tools/rfactor.py`.

Pass `--screenshot` (or `--out foo.jpeg`) to capture a headless Playwright render instead.

./utils/venv/bin/python3 utils/render_rfactor_track.py "fulbeck"
"""
import argparse
import asyncio
import json
import os
import subprocess
import sys
import tempfile
import webbrowser

# Add project root to sys.path
PROJECT_ROOT = os.environ.get('PROJECT_ROOT')
if not PROJECT_ROOT:
    raise KeyError('PROJECT_ROOT environment variable is not set')
sys.path.append(os.path.join(os.path.dirname(__file__), '..'))
from race_tools import rfactor, track_data  # noqa: E402
from race_tools.sanitize import clean_slug  # noqa: E402
from utils.render_ace_track import generate_tuner_html, invert_geojson_to_cartesian  # noqa: E402

# Constants
TRACK_DATA_DIR = os.path.join(PROJECT_ROOT, 'karting/data/tracks')
IMAGE_SIZE = 1280
AIW_UNPACKED_DIR = os.path.join(PROJECT_ROOT, 'karting/track_extractor/unpacked')
PARSE_AIW_SCRIPT = os.path.join(PROJECT_ROOT, 'karting/track_extractor/parse_aiw.py')


def reprocess_track(track_name: str) -> None:
    """
    Finds the corresponding .AIW file and re-runs parse_aiw.py to update GeoJSON.
    """
    def normalize(s: str) -> str:
        import re
        return re.sub(r'[^a-z0-9]', '', s.lower())

    norm_input = normalize(track_name)

    aiw_file = None
    if os.path.exists(AIW_UNPACKED_DIR):
        for f in os.listdir(AIW_UNPACKED_DIR):
            if not f.endswith('.AIW'):
                continue
            norm_f = normalize(f.replace('.AIW', '').replace('KSP_', ''))
            if norm_input in norm_f or norm_f in norm_input:
                aiw_file = os.path.join(AIW_UNPACKED_DIR, f)
                break

    if not aiw_file:
        print(f"Note: No matching AIW file found for '{track_name}' in {AIW_UNPACKED_DIR}. Skipping re-processing.")
        return

    print(f'Re-processing track data from {os.path.basename(aiw_file)}...')

    try:
        subprocess.run([sys.executable, PARSE_AIW_SCRIPT, aiw_file], check=True)
    except subprocess.CalledProcessError as e:
        print(f'Error during re-processing: {e}')
        sys.exit(1)


def resolve_geojson_by_alias(track_name: str) -> str | None:
    """
    Scans all track JSON sidecar files in TRACK_DATA_DIR for one whose `aliases` list
    contains track_name (case-insensitive). Returns the corresponding .geojson path, or None.
    """
    norm = track_name.strip().lower()
    if not os.path.exists(TRACK_DATA_DIR):
        return None
    for f in os.listdir(TRACK_DATA_DIR):
        if not f.endswith('.json'):
            continue
        json_path = os.path.join(TRACK_DATA_DIR, f)
        with open(json_path, 'r') as fh:
            data = json.load(fh)
        aliases = data.get('aliases', [])
        if any(a.strip().lower() == norm for a in aliases):
            geojson_path = json_path.replace('.json', '.geojson')
            if os.path.exists(geojson_path):
                return geojson_path
    return None


def locate_geojson(track_name: str) -> tuple[str, str]:
    """
    Locates the GeoJSON file corresponding to track_name in TRACK_DATA_DIR.
    Returns (geojson_path, resolved_slug).
    """
    slug = clean_slug(track_name)
    geojson_path = os.path.join(TRACK_DATA_DIR, f'{slug}.geojson')

    if not os.path.exists(geojson_path):
        # Try alias lookup via JSON sidecar files (e.g. "PFI" -> paul_fletcher_international_pro_2026)
        resolved = resolve_geojson_by_alias(track_name)
        if resolved:
            geojson_path = resolved
            slug = os.path.basename(resolved).replace('.geojson', '')
        else:
            found = False
            for f in os.listdir(TRACK_DATA_DIR):
                if slug in f and f.endswith('.geojson'):
                    geojson_path = os.path.join(TRACK_DATA_DIR, f)
                    slug = f.replace('.geojson', '')
                    found = True
                    break
            if not found:
                raise FileNotFoundError(f'Could not find GeoJSON for track: {track_name}')

    return geojson_path, slug


def resolve_rfactor_origin(
    track_name: str,
    geojson_path: str,
    resolved_slug: str
) -> rfactor.RFactorTrackOrigin:
    """
    Resolves the RFactorTrackOrigin using the input name, sidecar metadata, or resolved slug.
    """
    candidates: list[str] = [track_name]
    sidecar_path = f'{geojson_path[:-8]}.json' if geojson_path.endswith('.geojson') else ''
    sidecar_data: dict = {}
    if sidecar_path and os.path.exists(sidecar_path):
        try:
            with open(sidecar_path, 'r', encoding='utf-8') as fh:
                sidecar_data = json.load(fh)
        except Exception:
            sidecar_data = {}

    if sidecar_data.get('track_name'):
        candidates.append(sidecar_data['track_name'])
    candidates.append(resolved_slug.replace('_', ' '))
    aliases = sidecar_data.get('aliases', [])
    if isinstance(aliases, list):
        candidates.extend(aliases)

    seen: set[str] = set()
    for candidate in candidates:
        if not candidate or not isinstance(candidate, str):
            continue
        norm = candidate.strip()
        if not norm or norm.lower() in seen:
            continue
        seen.add(norm.lower())
        try:
            return rfactor.get_track_origin(norm)
        except ValueError:
            continue

    raise ValueError(
        f"Could not find rFactor origin for track '{track_name}' (slug '{resolved_slug}') in race_tools/rfactor.py"
    )


def launch_interactive_tuner(
    track_name: str,
    skip_extract: bool = False,
    output_path: str | None = None
) -> str:
    """
    Re-processes track AIW (unless skipped), loads geometry, and opens an interactive in-browser tuner.
    """
    if not skip_extract:
        reprocess_track(track_name)

    geojson_path, resolved_slug = locate_geojson(track_name)
    print(f'Loading track geometry from: {geojson_path}')
    with open(geojson_path, 'r', encoding='utf-8') as f:
        geojson_data = json.load(f)

    origin = resolve_rfactor_origin(track_name, geojson_path, resolved_slug)
    features = invert_geojson_to_cartesian(geojson_data, origin)
    m_per_deg_lat, m_per_deg_lon = track_data.wgs84_meters_per_degree(origin.lat)

    html_content = generate_tuner_html(
        track_slug=resolved_slug,
        origin=origin,
        features=features,
        m_per_deg_lat=m_per_deg_lat,
        m_per_deg_lon=m_per_deg_lon,
        sim_name='rFactor'
    )

    if output_path and output_path.endswith('.html'):
        output_html = os.path.abspath(output_path)
    else:
        output_html = os.path.abspath(f'{resolved_slug}_tune.html')

    with open(output_html, 'w', encoding='utf-8') as f:
        f.write(html_content)

    print('\n' + '=' * 72)
    print('rFactor Interactive Alignment Tuner')
    print(f'Track:  {resolved_slug}')
    print(f'Origin: ({origin.lat:.6f}, {origin.lon:.6f}), heading: {origin.heading}°')
    print(
        f'Current: track_data.Correction(north_m={origin.correction.north_m}, '
        f'east_m={origin.correction.east_m}, angle_deg={origin.correction.angle_deg})'
    )
    print('-' * 72)
    print('Interactive tuner HTML generated and opened in browser:')
    print(f'file://{output_html}')
    print('=' * 72 + '\n')

    try:
        webbrowser.open(f'file://{output_html}')
    except Exception as e:
        print(f'Notice: Could not automatically open browser ({e}). Please open the file URL above.')

    return output_html


async def render_track_async(
    track_name: str,
    skip_extract: bool = False,
    output_path: str | None = None
) -> str:
    """
    Renders the track boundaries using Playwright.
    """
    from playwright.async_api import async_playwright

    # 1. Re-process AIW if possible
    if not skip_extract:
        reprocess_track(track_name)

    # 2. Find and load GeoJSON
    geojson_path, slug = locate_geojson(track_name)

    with open(geojson_path, 'r') as f:
        geojson_data = json.load(f)

    # HTML Template for Leaflet
    html_template = '''
    <!DOCTYPE html>
    <html>
    <head>
        <title>Track Render</title>
        <link rel="stylesheet" href="https://unpkg.com/leaflet@1.9.4/dist/leaflet.css" />
        <script src="https://unpkg.com/leaflet@1.9.4/dist/leaflet.js"></script>
        <style>
            body, html, #map {{ margin: 0; padding: 0; width: 100%; height: 100%; background: black; }}
            .leaflet-control-attribution {{ display: none !important; }}
        </style>
    </head>
    <body>
        <div id="map"></div>
        <script>
            const geojsonData = {geojson_data};

            const map = L.map('map', {{
                zoomControl: false,
                attributionControl: false
            }});

            // Google Satellite Tiles
            L.tileLayer('https://mt1.google.com/vt/lyrs=s&x={{x}}&y={{y}}&z={{z}}', {{
                maxZoom: 20
            }}).addTo(map);

            const trackLayer = L.geoJSON(geojsonData, {{
                style: function(feature) {{
                    const name = (feature.properties.name || "").toLowerCase();
                    let color = "#0064ff";
                    let weight = 3;
                    let opacity = 1;

                    if (name.includes('left')) color = "#0096ff";
                    if (name.includes('right')) color = "#00c8ff";
                    if (name.includes('center')) {{
                        color = "#ffffff";
                        weight = 1;
                        opacity = 0.5;
                    }}

                    return {{
                        color: color,
                        weight: weight,
                        opacity: opacity,
                        fillOpacity: 0
                    }};
                }}
            }}).addTo(map);

            map.fitBounds(trackLayer.getBounds(), {{ padding: [50, 50] }});
        </script>
    </body>
    </html>
    '''

    # Create temporary HTML
    html_content = html_template.format(geojson_data=json.dumps(geojson_data))

    with tempfile.NamedTemporaryFile('w', suffix='.html', delete=False) as f:
        f.write(html_content)
        temp_html_path = f.name

    if not output_path:
        output_path = os.path.abspath(f'{slug}.jpeg')
    else:
        output_path = os.path.abspath(output_path)

    async with async_playwright() as p:
        browser = await p.chromium.launch(headless=True)
        page = await browser.new_page(viewport={'width': IMAGE_SIZE, 'height': IMAGE_SIZE})

        # Load the local HTML file
        await page.goto(f'file://{temp_html_path}')

        # Wait for tiles to load
        await page.wait_for_load_state('networkidle')
        await asyncio.sleep(2)  # Extra buffer for tile rendering

        await page.screenshot(path=output_path, type='jpeg', quality=95)
        await browser.close()

    os.unlink(temp_html_path)
    print(f'Saved track render to {output_path}')
    return output_path


def main():
    parser = argparse.ArgumentParser(
        description='Render or interactively align rFactor track on Google Satellite imagery'
    )
    parser.add_argument('track', help='Track name / slug (e.g. PFI, fulbeck)')
    parser.add_argument('--no-extract', action='store_true', help='Skip re-processing AIW file')
    parser.add_argument(
        '--out',
        default=None,
        help='Output file path (.html for interactive tuner, .jpeg/.png for screenshot)'
    )
    parser.add_argument(
        '--screenshot',
        action='store_true',
        help='Capture headless Playwright screenshot instead of opening interactive tuner'
    )
    args = parser.parse_args()

    is_screenshot = args.screenshot or (
        args.out and any(args.out.lower().endswith(ext) for ext in ('.jpg', '.jpeg', '.png'))
    )

    if is_screenshot:
        try:
            asyncio.run(render_track_async(
                track_name=args.track,
                skip_extract=args.no_extract,
                output_path=args.out
            ))
        except Exception as e:
            print(f'Error: {e}')
            raise
    else:
        try:
            launch_interactive_tuner(
                track_name=args.track,
                skip_extract=args.no_extract,
                output_path=args.out
            )
        except Exception as e:
            print(f'Error: {e}')
            raise


if __name__ == '__main__':
    main()
