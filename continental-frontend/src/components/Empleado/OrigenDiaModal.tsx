import { useState } from 'react'
import { X, Search } from 'lucide-react'
import { Button } from '@/components/ui/button'
import { CalendarService, type OrigenDia } from '@/services/calendarService'
import { fechaLocalISO } from '@/utils/fechaLocal'

/**
 * ¿De dónde viene la marca de un día? (2-dic-2026)
 *
 * Una "V" o una "S" puede venir de las vacaciones de la app, de un permiso
 * capturado con "Registrar Permiso/Incapacidad", del archivo de SAP o de una
 * reprogramación, y cada cosa vive en una pantalla distinta. Aquí se ve todo lo
 * registrado para el empleado en una fecha, con quién y cuándo lo registró, y
 * cuál es el registro que pinta el día. Solo consulta: no cambia nada.
 */

interface Props {
    show: boolean
    onClose: () => void
    empleadoId: number
    nombreEmpleado: string
    nomina?: number | string
}

const fechaHora = (iso?: string | null) => {
    if (!iso) return 'sin fecha'
    const d = new Date(iso)
    if (isNaN(d.getTime())) return iso
    return d.toLocaleString('es-MX', { day: '2-digit', month: '2-digit', year: 'numeric', hour: '2-digit', minute: '2-digit' })
}

const marcaLegible = (r: OrigenDia) => {
    if (!r.marcaEnCalendario) return 'El calendario no pinta ninguna marca ese día.'
    if (r.marcaEnCalendario === 'V') return 'El calendario pinta ese día como vacación (V).'
    if (r.marcaEnCalendario === 'DI') return 'El calendario pinta ese día como día inhábil (DI).'
    if (r.marcaEnCalendario === 'NL') return 'El calendario pinta ese día como no laborable (NL).'
    return `El calendario pinta ese día como permiso o incapacidad${r.tipoEnCalendario ? `: ${r.tipoEnCalendario}` : ''}.`
}

export const OrigenDiaModal = ({ show, onClose, empleadoId, nombreEmpleado, nomina }: Props) => {
    const [fecha, setFecha] = useState(fechaLocalISO(new Date()))
    const [cargando, setCargando] = useState(false)
    const [error, setError] = useState<string | null>(null)
    const [datos, setDatos] = useState<OrigenDia | null>(null)

    if (!show) return null

    const consultar = async () => {
        if (!fecha) return
        setCargando(true)
        setError(null)
        try {
            setDatos(await CalendarService.getOrigenDia(empleadoId, fecha))
        } catch (e) {
            setDatos(null)
            setError(e instanceof Error ? e.message : 'No se pudo consultar el día')
        } finally {
            setCargando(false)
        }
    }

    return (
        <div className="fixed inset-0 z-50 flex items-center justify-center bg-black/50">
            <div className="fixed inset-0 -z-10" onClick={onClose} />
            <div className="relative z-50 w-full max-w-2xl p-4">
                <div className="bg-white rounded-lg shadow-lg p-6 max-h-[85vh] overflow-y-auto">
                    <div className="flex items-start justify-between mb-3">
                        <div>
                            <h2 className="text-lg font-semibold flex items-center gap-2">
                                <Search className="h-5 w-5 text-continental-yellow" />
                                ¿De dónde viene la marca de un día?
                            </h2>
                            <p className="text-xs text-gray-700 mt-1">
                                Empleado: <span className="font-semibold">{nombreEmpleado}</span>
                                {nomina ? <span className="ml-1 text-gray-400">(Nómina {nomina})</span> : null}
                            </p>
                        </div>
                        <button onClick={onClose} className="text-gray-400 hover:text-gray-600 cursor-pointer" aria-label="Cerrar">
                            <X className="h-5 w-5" />
                        </button>
                    </div>

                    <p className="text-sm text-gray-600 mb-3">
                        Elige el día. Se muestra todo lo que la app tiene registrado para ese día y quién lo registró.
                        Solo es consulta, no cambia nada.
                    </p>

                    <div className="flex items-end gap-2 mb-4">
                        <div>
                            <label htmlFor="origen-dia-fecha" className="block text-sm font-medium text-gray-700 mb-1">Día</label>
                            <input
                                id="origen-dia-fecha"
                                type="date"
                                value={fecha}
                                onChange={(e) => setFecha(e.target.value)}
                                className="border border-gray-300 rounded px-2 py-2 text-sm"
                            />
                        </div>
                        <Button variant="continental" className="h-[38px]" onClick={consultar} disabled={cargando || !fecha}>
                            {cargando ? 'Consultando…' : 'Consultar'}
                        </Button>
                    </div>

                    {error && (
                        <div className="bg-red-50 border border-red-200 rounded p-3 text-sm text-red-800">{error}</div>
                    )}

                    {datos && (
                        <div className="space-y-3">
                            <p className="text-sm font-medium text-continental-black">{marcaLegible(datos)}</p>

                            {datos.registros.length === 0 ? (
                                <p className="text-sm text-gray-600">La app no tiene ningún registro para ese día.</p>
                            ) : (
                                <ul className="space-y-2">
                                    {datos.registros.map((r) => (
                                        <li
                                            key={`${r.fuente}-${r.id}`}
                                            className={`border rounded p-3 text-sm ${r.pintaElDia ? 'border-amber-400 bg-amber-50' : 'border-gray-200'}`}
                                        >
                                            <div className="flex items-center justify-between gap-2 flex-wrap">
                                                <span className="font-semibold text-continental-black">{r.fuente}</span>
                                                <span className="text-xs text-gray-600">
                                                    {r.pintaElDia ? 'Este registro es el que pinta el día · ' : ''}
                                                    {r.estado}{!r.vigente ? ' (ya no cuenta)' : ''}
                                                </span>
                                            </div>
                                            <p className="text-gray-800 mt-1">{r.descripcion}</p>
                                            <p className="text-gray-700 mt-1">
                                                <span className="font-medium">{r.origen}</span>
                                                {r.fechaRegistro ? ` · registrado el ${fechaHora(r.fechaRegistro)}` : ''}
                                                {r.registradoPor ? ` · por ${r.registradoPor}` : ''}
                                            </p>
                                            {r.observaciones && <p className="text-gray-600 mt-1">Nota: {r.observaciones}</p>}
                                        </li>
                                    ))}
                                </ul>
                            )}
                        </div>
                    )}
                </div>
            </div>
        </div>
    )
}

export default OrigenDiaModal
