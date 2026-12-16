import { Search, X } from "lucide-react";
import { Input } from "@/components/ui/input";

/**
 * Buscador de las tablas de Vacaciones (15-dic-2026): mismo aspecto que el de
 * Plantilla. Filtra en pantalla por nombre, nómina, área o grupo; no vuelve a
 * consultar al servidor.
 */

/** Minúsculas y sin acentos, para que "solis" encuentre "SOLÍS". */
const normalizar = (texto: string) =>
  texto.normalize("NFD").replace(/[̀-ͯ]/g, "").toLowerCase().trim();

/** ¿Algún campo contiene todas las palabras buscadas? Vacío = todo coincide. */
export const coincideBusqueda = (busqueda: string, ...campos: (string | number | null | undefined)[]) => {
  const palabras = normalizar(busqueda).split(/\s+/).filter(Boolean);
  if (palabras.length === 0) return true;
  const texto = normalizar(campos.filter((c) => c !== null && c !== undefined).join(" "));
  return palabras.every((p) => texto.includes(p));
};

export const BuscadorTabla = ({
  valor,
  onCambio,
  placeholder = "Busca por nombre, nómina, área o grupo",
  className = "",
}: {
  valor: string;
  onCambio: (valor: string) => void;
  placeholder?: string;
  className?: string;
}) => (
  <div className={`relative w-full max-w-md ${className}`}>
    <Search size={16} className="absolute left-3 top-1/2 -translate-y-1/2 text-gray-400" />
    <Input
      type="text"
      placeholder={placeholder}
      value={valor}
      onChange={(e) => onCambio(e.target.value)}
      className="w-full border-continental-gray-3 pl-10 pr-8"
    />
    {valor && (
      <button
        type="button"
        aria-label="Limpiar búsqueda"
        className="absolute right-2 top-1/2 -translate-y-1/2 text-gray-400 hover:text-gray-700"
        onClick={() => onCambio("")}
      >
        <X size={14} />
      </button>
    )}
  </div>
);

export default BuscadorTabla;
