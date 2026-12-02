/**
 * Permisos del archivo de SAP guardados con el día y el mes invertidos
 * (2-dic-2026): listarlos y regresarlos a su fecha. Solo superusuario.
 */
import { httpClient } from '@/services/httpClient';
import type { ApiResponse } from '@/interfaces/Api.interface';

export interface FechaInvertidaSap {
  id: number;
  nomina: number;
  nombre: string;
  nombreArea: string;
  nombreGrupo: string;
  clAbPre?: number | null;
  clase: string;
  desdeGuardada: string;
  hastaGuardada: string;
  desdeProbable: string;
  hastaProbable: string;
  fechaCarga: string;
  confianza: 'Alta' | 'Revisar en SAP' | string;
  motivo: string;
  yaExisteConFechaCorrecta: boolean;
}

export interface FechasInvertidasSapResponse {
  fechaConsulta: string;
  registros: FechaInvertidaSap[];
}

export interface CorregirFechasInvertidasResponse {
  corregidos: number;
  duplicadosQuitados: number;
  omitidos: string[];
}

const mensaje = (error: unknown, porOmision: string) => {
  const e = error as { message?: string; errorMsg?: string; response?: { data?: { errorMsg?: string } } };
  return e?.response?.data?.errorMsg || e?.errorMsg || e?.message || porOmision;
};

export const fechasInvertidasSapService = {
  async listar(): Promise<FechasInvertidasSapResponse> {
    try {
      const response = await httpClient.get<ApiResponse<FechasInvertidasSapResponse>>(
        '/api/permisos-incapacidades/fechas-invertidas', undefined, { timeout: 60000 }
      );
      if (!response.success || !response.data) throw new Error(response.errorMsg || 'No se pudo consultar');
      return response.data as unknown as FechasInvertidasSapResponse;
    } catch (error) {
      throw new Error(mensaje(error, 'No se pudieron consultar los permisos con fecha invertida.'));
    }
  },

  async corregir(ids: number[]): Promise<CorregirFechasInvertidasResponse> {
    try {
      const response = await httpClient.post<ApiResponse<CorregirFechasInvertidasResponse>>(
        '/api/permisos-incapacidades/fechas-invertidas/corregir', { ids }, { timeout: 60000 }
      );
      if (!response.success || !response.data) throw new Error(response.errorMsg || 'No se pudo corregir');
      return response.data as unknown as CorregirFechasInvertidasResponse;
    } catch (error) {
      throw new Error(mensaje(error, 'No se pudieron corregir las fechas.'));
    }
  },
};
